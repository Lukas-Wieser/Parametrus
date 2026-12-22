// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.VisualTree;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Parametrus.Core.Graph;
using Parametrus.Core.Nodes;
using Parametrus.Core.Serialization;
using Parametrus.Editor.Avalonia;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Parametrus.Editor.Avalonia.Tests.TestApp))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]
// The headless session (one UI thread, static font/resource managers, SolveControl.Wait) is shared: tests must not overlap.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Parametrus.Editor.Avalonia.Tests
{
    public sealed class TestApp : Application
    {
        public override void Initialize() => AvaloniaEditor.AddStyles(this);

        public static AppBuilder BuildAvaloniaApp()
        {
            NodeRegistry.Register(typeof(Parametrus.Blender.BlenderHost).Assembly);
            AvaloniaEditor.LoadLibraries();
            NodeUsage.InMemoryOnly = true;     // tests must not change the user's node usage counts
            return AppBuilder.Configure<TestApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
        }
    }

    public class EditorTests
    {
        private static NodeGraph Portal(string hostPrefix)
        {
            var json = File.ReadAllText("portal-frame.prmtrs").Replace("tekla.model.beam", hostPrefix + "beam").Replace("tekla.model.column", hostPrefix + "column");
            return GraphSerializer.Deserialize(json).Graph;
        }

        [AvaloniaFact]
        public void Window_opens_solves_and_renders_the_graph()
        {
            var win = new MainWindow();
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var g = Portal("blender.struct.");
            foreach (var n in g.Nodes.Where(n => n.Inputs.Any(i => i.Name == "Run"))) n.Inputs.First(i => i.Name == "Run").PersistentData = Parametrus.Core.Data.DataTree.FromItem(false);
            canvas.LoadGraph(g);
            var report = canvas.SolveNow();
            Assert.Equal(12, g.Nodes.Count);
            Assert.Equal(0, report.Errors);
            var panel = g.Nodes.OfType<PanelNode>().Single();
            Assert.Contains("24000", panel.DisplayText);

            var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Shot(frame, "textbox.png");
            Assert.True(frame.PixelSize.Width > 600);
        }

        [AvaloniaFact]
        public void Add_connect_and_delete_with_the_canvas_api()
        {
            var win = new MainWindow();
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var slider = canvas.AddNode(NodeRegistry.All.First(i => i.Id == "core.input.slider"), new Point(0, 0));
            var add = canvas.AddNode(NodeRegistry.All.First(i => i.Id == "std.math.add"), new Point(200, 0));
            Assert.NotNull(slider); Assert.NotNull(add);
            canvas.Graph.Connect(slider.Outputs[0], add.Inputs[0]);
            add.Inputs[1].SetPersistentValue(2.0);
            ((SliderNode)slider).Value = 5;
            canvas.SolveNow();
            Assert.Equal(7.0, add.Outputs[0].Data.FirstItem);
            Assert.True(canvas.IsDirty);

            canvas.SetSelection(add);
            canvas.Duplicate();
            Assert.Equal(3, canvas.Graph.Nodes.Count);
            canvas.DeleteSelection();
            Assert.Equal(2, canvas.Graph.Nodes.Count);
        }

        private static (MainWindow win, GraphCanvas canvas) Open()
        {
            var win = new MainWindow();
            win.Show();
            return (win, win.GetVisualDescendants().OfType<GraphCanvas>().Single());
        }

        private static Node Add(GraphCanvas c, string id, double x = 0, double y = 0) => c.AddNode(NodeRegistry.All.First(i => i.Id == id), new Point(x, y));

        [AvaloniaFact]
        public void Export_as_gh_writes_a_file_that_imports_again_with_output_modifiers()
        {
            var (win, canvas) = Open();
            var a = Add(canvas, "core.input.slider", 0, 0);
            var b = Add(canvas, "std.math.negate", 250, 0);
            var c = Add(canvas, "std.list.count", 500, 0);
            canvas.Graph.Connect(a.Outputs[0], b.Inputs[0]);
            canvas.Graph.Connect(b.Outputs[0], c.Inputs[0]);
            b.Outputs[0].SetModifier(PortModifier.Separate | PortModifier.Reverse);
            canvas.SolveNow();
            Assert.Equal(1, c.Outputs[0].Data.BranchCount);   // separated: one branch per item, counted per branch
            var path = Path.Combine(Path.GetTempPath(), "parametrus-export-test.gh");
            var task = win.ExportGhFile(path, ask: false);
            var until = System.DateTime.Now.AddSeconds(30);
            while (!task.IsCompleted && System.DateTime.Now < until) { global::Avalonia.Threading.Dispatcher.UIThread.RunJobs(); System.Threading.Thread.Sleep(10); }
            Assert.True(task.IsCompleted);
            var r = task.Result;
            Assert.NotNull(r);
            Assert.True(File.Exists(path));
            Assert.Equal(0, r.DroppedWires);
            var back = GraphSerializer.Deserialize(new Parametrus.GhImport.Converter().Convert(File.ReadAllBytes(path), "t.gh").Json);
            var neg = back.Graph.Nodes.Single(n => n.Info.Id == "std.math.negate");
            Assert.Equal(PortModifier.Separate | PortModifier.Reverse, neg.Outputs[0].Modifier);
            Assert.Equal(2, back.Graph.Wires.Count());
        }

        [AvaloniaFact]
        public void Align_and_distribute_selected_nodes_by_menu_and_keys()
        {
            var (win, canvas) = Open();
            var a = Add(canvas, "core.input.slider", 0, 0);
            var b = Add(canvas, "core.input.slider", 137, 80);
            var c = Add(canvas, "core.input.slider", 61, 400);
            canvas.SetSelection(a, b, c);
            canvas.AlignSelection(GraphCanvas.AlignMode.Left);
            Assert.Equal(a.X, b.X); Assert.Equal(a.X, c.X);
            canvas.Focus();
            win.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);           // align top
            Assert.Equal(a.Y, b.Y); Assert.Equal(a.Y, c.Y);
            canvas.Undo();
            a = canvas.Graph.Find(a.Id); b = canvas.Graph.Find(b.Id); c = canvas.Graph.Find(c.Id);
            canvas.SetSelection(a, b, c);
            canvas.Focus();
            win.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Alt | RawInputModifiers.Shift);   // distribute vertically
            Assert.Equal(b.Y - a.Y, c.Y - b.Y, 0);
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void Enable_and_preview_apply_to_all_selected_and_remote_nodes_start_collapsed()
        {
            var (win, canvas) = Open();
            var a = Add(canvas, "core.input.slider");
            var b = Add(canvas, "std.math.add", 200);
            var r = Add(canvas, "core.remote.receiver", 400);
            Assert.Equal(1, r.Collapse);
            Assert.Equal(0, b.Collapse);
            canvas.SetSelection(a, b);
            canvas.SetEnabled(canvas.Selection.ToList(), false);
            canvas.SetPreview(canvas.Selection.ToList(), false);
            Assert.False(a.Enabled); Assert.False(b.Enabled); Assert.True(r.Enabled);
            Assert.False(a.Preview); Assert.False(b.Preview); Assert.True(r.Preview);
            canvas.Undo();
            Assert.True(canvas.Graph.Nodes.Single(n => n.Id == a.Id).Preview);
            Assert.False(canvas.Graph.Nodes.Single(n => n.Id == a.Id).Enabled);
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void Group_selection_is_saved_and_undoable()
        {
            var (win, canvas) = Open();
            var a = Add(canvas, "core.input.slider");
            var b = Add(canvas, "std.math.add", 200);
            canvas.SetSelection(a, b);
            canvas.GroupSelection("Stützen");
            var g = Assert.Single(canvas.Graph.Groups);
            Assert.Equal("Stützen", g.Name);
            Assert.True(g.Members.SetEquals(new[] { a.Id, b.Id }));
            var copy = Parametrus.Core.Serialization.GraphSerializer.Deserialize(Parametrus.Core.Serialization.GraphSerializer.Serialize(canvas.Graph)).Graph;
            Assert.Equal("Stützen", Assert.Single(copy.Groups).Name);
            canvas.Undo();
            Assert.Empty(canvas.Graph.Groups);
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void Undo_and_redo_restore_the_graph()
        {
            var (win, canvas) = Open();
            Assert.False(canvas.CanUndo);
            var s = (SliderNode)Add(canvas, "core.input.slider");
            var add = Add(canvas, "std.math.add", 200);
            Assert.Equal(2, canvas.Graph.Nodes.Count);
            canvas.Snapshot();
            canvas.Graph.Connect(s.Outputs[0], add.Inputs[0]);
            canvas.MarkChanged();
            Assert.Single(canvas.Graph.Wires);

            canvas.Undo();                                   // wire gone
            Assert.Empty(canvas.Graph.Wires);
            Assert.Equal(2, canvas.Graph.Nodes.Count);
            canvas.Undo();                                   // second node gone
            Assert.Single(canvas.Graph.Nodes);
            canvas.Redo(); canvas.Redo();
            Assert.Equal(2, canvas.Graph.Nodes.Count);
            Assert.Single(canvas.Graph.Wires);

            canvas.SetSelection(canvas.Graph.Nodes.ToArray());
            win.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Empty(canvas.Graph.Nodes);
            win.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(2, canvas.Graph.Nodes.Count);
            Assert.Equal(2, canvas.Selection.Count);         // selection survives undo
        }

        [AvaloniaFact]
        public void Script_editor_checks_applies_and_is_one_undo_step()
        {
            var (win, canvas) = Open();
            var sn = (Parametrus.Scripting.ScriptNode)Add(canvas, "script.csharp");
            sn.Inputs[0].SetPersistentValue(2.0);
            sn.Inputs[1].SetPersistentValue(3.0);
            canvas.SolveNow();
            Assert.Equal(5.0, sn.Outputs[0].Data.FirstItem);

            var ed = canvas.EditScript(sn);
            Assert.True(ed.Check());
            ed.Code = "result = a * b + c;";
            Assert.False(ed.Check());                         // c is unknown
            ed.Code = "result = a * b;";
            Assert.True(ed.Apply(close: true));
            canvas.SolveNow();
            Assert.Equal(6.0, sn.Outputs[0].Data.FirstItem);

            canvas.Undo();
            var restored = canvas.Graph.Nodes.OfType<Parametrus.Scripting.ScriptNode>().Single();
            Assert.Contains("a + b", restored.Code);
        }

        [AvaloniaFact]
        public void Stair_tower_frame_opens_as_csharp_script()
        {
            var (win, canvas) = Open();
            var st = Add(canvas, "std.struct.stairtowerframe");
            var panel = Add(canvas, "core.param.text", 900);
            canvas.Graph.Connect(st.Outputs[36], panel.Inputs[0]);           // Report
            canvas.SolveNow();
            var before = st.Outputs[36].Data.ToDisplayString(1000, 1000);
            Assert.True(GraphCanvas.CanOpenAsScript(st));

            var sc = canvas.OpenAsScript(st);
            Assert.NotNull(sc);
            Assert.DoesNotContain(canvas.Graph.Nodes, n => n.Info?.Id == "std.struct.stairtowerframe");
            Assert.Contains(canvas.Graph.Wires, w => w.Source == sc.Outputs[36] && w.Target == panel.Inputs[0]);
            canvas.SolveNow();
            Assert.Equal(before, sc.Outputs[36].Data.ToDisplayString(1000, 1000));

            canvas.Undo();                                                      // one step back: the node is there again
            Assert.Contains(canvas.Graph.Nodes, n => n.Info?.Id == "std.struct.stairtowerframe");
            Assert.DoesNotContain(canvas.Graph.Nodes, n => n is Parametrus.Scripting.ScriptNode);
        }

        [AvaloniaFact]
        public void Script_editor_renders()
        {
            var (win, canvas) = Open();
            var sn = (Parametrus.Scripting.ScriptNode)Add(canvas, "script.csharp");
            var ed = canvas.EditScript(sn);
            var frame = ed.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Shot(frame, "script-editor.png");
            ed.Close();
        }

        [AvaloniaFact]
        public void Python_editor_checks_applies_and_renders()
        {
            var (win, canvas) = Open();
            var sn = (Parametrus.Scripting.PythonScriptNode)Add(canvas, "script.python");
            sn.Inputs[0].SetPersistentValue(2.0);
            sn.Inputs[1].SetPersistentValue(3.0);
            canvas.SolveNow();
            Assert.Equal(5.0, sn.Outputs[0].Data.FirstItem);

            var ed = canvas.EditScript(sn);
            Assert.True(ed.Check());
            ed.Code = "result = a * (b +\n";
            Assert.False(ed.Check());                         // syntax error
            ed.Code = "import math\nresult = a * b + math.floor(0.5)\n";
            var frame = ed.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Shot(frame, "python-editor.png");
            Assert.True(ed.Apply(close: true));
            canvas.SolveNow();
            Assert.Equal(6.0, sn.Outputs[0].Data.FirstItem);

            canvas.Undo();
            var restored = canvas.Graph.Nodes.OfType<Parametrus.Scripting.PythonScriptNode>().Single();
            Assert.Contains("a + b", restored.Code);
            canvas.IsDirty = false;
        }

        [AvaloniaFact]
        public void Custom_node_from_selection_edit_and_unpack()
        {
            var (win, canvas) = Open();
            var a = (SliderNode)Add(canvas, "core.input.slider");
            a.Value = 4;
            var add = Add(canvas, "std.math.add", 250);
            var mul = Add(canvas, "std.math.multiply", 500);
            canvas.Graph.Connect(a.Outputs[0], add.Inputs[0]);
            add.Inputs[1].SetPersistentValue(1.0);
            canvas.Graph.Connect(add.Outputs[0], mul.Inputs[0]);
            mul.Inputs[1].SetPersistentValue(10.0);
            canvas.SolveNow();
            Assert.Equal(50.0, mul.Outputs[0].Data.FirstItem);

            // the inner part (add) becomes a custom node
            var def = ComponentLibrary.FromSelection(canvas.Graph, new[] { add }, "Plus one", out var srcs, out var dsts);
            def.Id = ComponentDefinition.MakeId(def.Name);
            ComponentLibrary.Register(def);
            canvas.Snapshot();
            var inst = ComponentLibrary.ReplaceSelection(canvas.Graph, new[] { add }, def, srcs, dsts);
            canvas.MarkChanged();
            canvas.SolveNow();
            Assert.Equal(50.0, mul.Outputs[0].Data.FirstItem);
            Assert.Contains(canvas.Graph.Nodes, n => n is ComponentNode);

            // edit the content in the custom node editor: +1 becomes +2
            var ed = new ComponentEditorWindow(def, inst);
            ed.Show();
            var inner = ed.Canvas.Graph.Nodes.Single(n => n.Info?.Id == "std.math.add");
            inner.Inputs[1].SetPersistentValue(2.0);
            Shot(ed.CaptureRenderedFrame(), "component-editor.png");
            var saveLib = ed.GetVisualDescendants().OfType<global::Avalonia.Controls.CheckBox>().First(c => (c.Content as string) == "Save in library");
            saveLib.IsChecked = false;                       // do not write into the user's library
            var t = ed.SaveAndClose();
            Assert.True(t.IsCompleted && t.Result);
            canvas.Snapshot();
            ComponentLibrary.UpdateInstances(canvas.Graph, def);
            canvas.MarkChanged();
            canvas.SolveNow();
            Assert.Equal(60.0, mul.Outputs[0].Data.FirstItem);

            // unpack: the content is back in the main graph and the result is unchanged
            canvas.Unpack(canvas.Graph.Nodes.OfType<ComponentNode>().Single());
            canvas.SolveNow();
            Assert.DoesNotContain(canvas.Graph.Nodes, n => n is ComponentNode);
            Assert.Equal(60.0, mul.Outputs[0].Data.FirstItem);
            ComponentLibrary.Remove(def.Id);
        }

        [AvaloniaFact]
        public void Preview_shows_points_and_lines()
        {
            var (win, canvas) = Open();
            canvas.LoadGraph(Portal("blender.struct."));
            foreach (var n in canvas.Graph.Nodes.Where(n => n.Inputs.Any(i => i.Name == "Run"))) n.Inputs.First(i => i.Name == "Run").PersistentData = Parametrus.Core.Data.DataTree.FromItem(false);
            canvas.SolveNow();
            var view = win.GetVisualDescendants().OfType<PreviewView>().Single();
            Assert.False(view.ShowPoints);                     // off by default
            view.ShowPoints = true;
            view.Collect(true);
            Assert.True(view.Surface.ItemCount >= 10, "items: " + view.Surface.ItemCount);   // 5 foot points + 5 head points
            for (int i = 0; i < 50 && view.Surface.Frames == 0; i++) { System.Threading.Thread.Sleep(20); global::Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            Assert.True(view.Surface.Frames > 0);
            Shot(win.CaptureRenderedFrame(), "main-window.png");
        }

        private static void Shot(global::Avalonia.Media.Imaging.Bitmap frame, string name)
        {
            var dir = System.Environment.GetEnvironmentVariable("PARAMETRUS_SCREENSHOTS");
            if (!string.IsNullOrEmpty(dir) && frame != null) frame.Save(Path.Combine(dir, name));
        }

        [AvaloniaFact]
        public void Keyboard_select_all_and_delete()
        {
            var win = new MainWindow();
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            canvas.LoadGraph(Portal("blender.struct."));
            canvas.Focus();
            win.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            Assert.Equal(12, canvas.Selection.Count);
            win.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Empty(canvas.Graph.Nodes);
        }
            [AvaloniaFact]
        public void Node_icons_are_read_from_the_wpf_table()
        {
            Assert.True(NodeIcons.Map.Count > 200, "icons: " + NodeIcons.Map.Count);
            Assert.Empty(NodeIcons.InvalidIcons());
        }

        [AvaloniaFact]
        public void Ribbon_shows_categories_and_adds_nodes()
        {
            var win = new MainWindow();
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var ribbon = win.Ribbon;
            Assert.Contains("Math", ribbon.TabNames);
            ribbon.Select("Math");
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Contains(ribbon.ShownNodes, n => n.Category == "Math");
            Assert.DoesNotContain(ribbon.ShownNodes, n => n.Category != "Math");

            // click on the first node button
            var info = ribbon.ShownNodes.First();
            var button = ribbon.GetVisualDescendants().OfType<global::Avalonia.Controls.Border>().First(b => b.Tag == info);
            var p = button.TranslatePoint(new global::Avalonia.Point(button.Bounds.Width / 2, button.Bounds.Height / 2), win).Value;
            win.MouseDown(p, MouseButton.Left);
            win.MouseUp(p, MouseButton.Left);
            Assert.Empty(canvas.Graph.Nodes);          // the click only starts placing
            Assert.True(canvas.IsPlacing);
            var at = canvas.TranslatePoint(new global::Avalonia.Point(300, 200), win).Value;
            win.MouseMove(at);
            win.MouseDown(at, MouseButton.Left);
            win.MouseUp(at, MouseButton.Left);
            Assert.False(canvas.IsPlacing);
            Assert.Single(canvas.Graph.Nodes);
            Assert.Equal(info.Id, canvas.Graph.Nodes[0].Info.Id);

            // search across categories
            win.GetVisualDescendants().OfType<global::Avalonia.Controls.TextBox>().First(t => t.Watermark?.ToString()?.StartsWith("Search") == true).Text = "slider";
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Contains(ribbon.ShownNodes, n => n.Name.IndexOf("Slider", System.StringComparison.OrdinalIgnoreCase) >= 0);
            Shot(win.CaptureRenderedFrame(), "ribbon-search.png");
            win.GetVisualDescendants().OfType<global::Avalonia.Controls.TextBox>().First(t => t.Watermark?.ToString()?.StartsWith("Search") == true).Text = "";
            ribbon.Select("Math");
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Shot(win.CaptureRenderedFrame(), "ribbon.png");
        }
    
        [AvaloniaFact]
        public async System.Threading.Tasks.Task BriefInfoClosesByItself()
        {
            var owner = new global::Avalonia.Controls.Window();
            owner.Show();
            var t = Dialogs.Info(owner, "x", "Started", 100);
            await System.Threading.Tasks.Task.WhenAny(t, System.Threading.Tasks.Task.Delay(3000));
            Assert.True(t.IsCompleted);
            owner.Close();
        }

        [Fact]
        public void PaletteStartsAtTheCurrentColour()
        {
            foreach (var hex in new[] { "#2A3B4C", "#F2EFE6", "#808080", "#FF0000", "#123456" })
            {
                var c = global::Avalonia.Media.Color.Parse(hex);
                var (h, s, l) = ColorPalette.ToHsl(c);
                Assert.Equal(hex, ColorPalette.Hex(ColorPalette.FromHsl(h, s, l)));
            }
        }

        [AvaloniaFact]
        public void InfoPanelScrollsLongContent()
        {
            var win = new MainWindow { Width = 1000, Height = 500 };
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var g = new NodeGraph();
            var p = g.Add(new PanelNode { Text = string.Join("\n", Enumerable.Range(0, 300)) }, 0, 0);
            canvas.LoadGraph(g);
            canvas.SolveNow();
            canvas.SetSelection(p);
            win.UpdateLayout();
            var info = win.GetVisualDescendants().OfType<InspectorPanel>().Single();
            Shot(win.CaptureRenderedFrame(), "info-scroll.png");
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
            Assert.True(info.Extent.Height > info.Viewport.Height + 100, $"extent {info.Extent.Height}, viewport {info.Viewport.Height}");
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void InfoPanelCollapsesDataTrees()
        {
            var win = new MainWindow { Width = 1000, Height = 900 };
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var g = new NodeGraph();
            var p = g.Add(new PanelNode { Text = "x" }, 0, 0);
            var data = new Parametrus.Core.Data.DataTree();
            data.AddRange(new object[] { 111.0, 222.0 }, new Parametrus.Core.Data.DataPath(0));
            data.AddRange(new object[] { 333.0 }, new Parametrus.Core.Data.DataPath(1));
            p.Inputs[0].PersistentData = data;
            canvas.LoadGraph(g);
            canvas.SolveNow();
            canvas.SetSelection(p);
            var info = win.GetVisualDescendants().OfType<InspectorPanel>().Single();
            info.Update(canvas);
            win.UpdateLayout();
            var box = info.GetVisualDescendants().OfType<global::Avalonia.Controls.CheckBox>().Single();
            bool Shows(string item) => info.GetVisualDescendants().OfType<global::Avalonia.Controls.SelectableTextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text != null && t.Text.Contains(item));
            var before = box.IsChecked;

            box.IsChecked = false;
            win.UpdateLayout();
            Assert.True(Shows("333"));
            Shot(win.CaptureRenderedFrame(), "info-tree-open.png");

            info.GetVisualDescendants().OfType<global::Avalonia.Controls.CheckBox>().Single().IsChecked = true;
            win.UpdateLayout();
            Assert.False(Shows("111"));
            Assert.False(Shows("333"));
            Shot(win.CaptureRenderedFrame(), "info-tree-collapsed.png");

            info.GetVisualDescendants().OfType<global::Avalonia.Controls.CheckBox>().Single().IsChecked = before;
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void InfoPanelMessagesAreOneSelectableText()
        {
            var win = new MainWindow { Width = 1000, Height = 900 };
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var g = new NodeGraph();
            var p = g.Add(new PanelNode(), 0, 0);
            canvas.LoadGraph(g);
            canvas.SolveNow();
            p.AddMessage(MessageLevel.Error, "first error");
            p.AddMessage(MessageLevel.Error, "second error");
            p.AddMessage(MessageLevel.Warning, "a warning");
            canvas.SetSelection(p);
            var info = win.GetVisualDescendants().OfType<InspectorPanel>().Single();
            info.Update(canvas);
            win.UpdateLayout();
            Shot(win.CaptureRenderedFrame(), "info-messages.png");
            // all messages in one block: a selection can span several lines
            var block = info.GetVisualDescendants().OfType<global::Avalonia.Controls.SelectableTextBlock>()
                .Single(t => t.Inlines != null && t.Inlines.OfType<global::Avalonia.Controls.Documents.Run>().Any(r => r.Text == "first error"));
            block.SelectAll();
            var sel = block.SelectedText;
            Assert.Contains("first error", sel);
            Assert.Contains("second error", sel);
            Assert.Contains("a warning", sel);
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public async System.Threading.Tasks.Task HoveringAPortShowsItsData()
        {
            var win = new MainWindow { Width = 1000, Height = 600 };
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var g = new NodeGraph();
            var s = g.Add(new SliderNode { Min = 0, Max = 10 }, 0, 0);
            s.Value = 4;
            canvas.LoadGraph(g);
            canvas.SolveNow();
            Assert.Contains("4", GraphCanvas.PortTipText(s.Outputs[0]));
            Assert.Contains("1 item", GraphCanvas.PortTipText(s.Outputs[0]));
            var big = new Parametrus.Core.Data.DataTree();
            for (int b = 0; b < 50; b++) big.AddRange(Enumerable.Range(0, 5000).Cast<object>(), new Parametrus.Core.Data.DataPath(b));
            var p = new PanelNode(); g.Add(p, 300, 0); p.Inputs[0].PersistentData = big;
            Assert.True(GraphCanvas.PortTipText(p.Inputs[0]).Split('\n').Length <= 30);
            // sweep over the canvas until the hint of the output shows up
            bool open = false;
            for (int x = 0; x < 600 && !open; x += 3)
                for (int y = 0; y < 400 && !open; y += 3)
                {
                    win.MouseMove(new Point(x, y + 180));
                    if (canvas.HoveredPort == null) continue;
                    await System.Threading.Tasks.Task.Delay(1200);
                    open = global::Avalonia.Controls.ToolTip.GetTip(canvas) != null;
                }
            Assert.True(open);
            Shot(win.CaptureRenderedFrame(), "port-hover.png");
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void DraggedWireShowsWhichPortsFit()
        {
            var win = new MainWindow { Width = 1000, Height = 600 };
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var json = File.ReadAllText("portal-frame.prmtrs").Replace("tekla.model.beam", "blender.struct.beam").Replace("tekla.model.column", "blender.struct.column");
            var g = GraphSerializer.Deserialize(json).Graph;
            canvas.LoadGraph(g);
            canvas.ZoomToFit();
            win.UpdateLayout();
            canvas.ZoomToFit();
            var src = g.Nodes.OfType<SliderNode>().First().Outputs[0];
            var dst = g.Nodes.First(n => n.Inputs.Count > 2 && n.Info?.Id?.StartsWith("multi.") == true);
            var off = canvas.TranslatePoint(new Point(0, 0), win) ?? new Point(0, 0);
            win.MouseMove(canvas.PortScreenPosition(src) + off);
            win.MouseDown(canvas.PortScreenPosition(src) + off, MouseButton.Left);
            win.MouseMove(canvas.PortScreenPosition(dst.Inputs[1]) + off + new Point(20, 0));
            win.MouseMove(canvas.PortScreenPosition(dst.Inputs[1]) + off + new Point(2, 0));
            Assert.Equal(dst, canvas.WireOverNode);
            Shot(win.CaptureRenderedFrame(), "wire-compat.png");
            win.MouseUp(new Point(5, 590), MouseButton.Left);
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void SelectedRemoteNodeShowsItsLinks()
        {
            var win = new MainWindow { Width = 1000, Height = 600 };
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var g = new NodeGraph();
            var s = g.Add(new RemoteSenderNode { Key = "X" }, 0, 0);
            var r1 = g.Add(new RemoteReceiverNode { Key = "X" }, 300, -80);
            var r2 = g.Add(new RemoteReceiverNode { Key = "X" }, 300, 80);
            g.Add(new RemoteReceiverNode { Key = "Y" }, 300, 200);
            canvas.LoadGraph(g);
            canvas.ZoomToFit();
            Assert.Empty(canvas.RemoteLinks());
            canvas.SetSelection(r1);
            Assert.Single(canvas.RemoteLinks());
            canvas.SetSelection(s);
            Assert.Equal(new Node[] { r1, r2 }, canvas.RemoteLinks().Select(l => (Node)l.Receiver));
            Shot(win.CaptureRenderedFrame(), "remote-links.png");
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void PanesSideBySideResizeCorrectly()
        {
            var d = new SideDock(new global::Avalonia.Controls.Border { Background = global::Avalonia.Media.Brushes.Gray }, "0;380:A*1;380:B*1", false,
                ("A", new global::Avalonia.Controls.TextBlock { Text = "a" }), ("B", new global::Avalonia.Controls.TextBlock { Text = "b" }));
            var win = new global::Avalonia.Controls.Window { Width = 1400, Height = 600, Content = d };
            win.Show();
            void Dump(string t) => System.Console.WriteLine(t + ": " + string.Join(" | ", d.ColumnDefinitions.Select(c => c.Width + "=" + c.ActualWidth.ToString("0"))));
            Dump("start");
            var splitters = d.Children.OfType<global::Avalonia.Controls.Border>().Where(b => b.Width == 5).ToList();
            foreach (var (sp, dx) in new[] { (splitters[0], -100.0), (splitters[1], -100.0), (splitters[1], 150.0), (splitters[0], 100.0) })
            {
                var c = sp.TranslatePoint(new Point(2, 100), win).Value;
                win.MouseMove(c); win.MouseDown(c, MouseButton.Left);
                for (int i = 1; i <= 5; i++) win.MouseMove(c + new Point(dx * i / 5, 0));
                win.MouseUp(c + new Point(dx, 0), MouseButton.Left);
                Dump("drag " + splitters.IndexOf(sp) + " by " + dx);
            }
            // canvas|A: only A changes; A|B: their sum stays (GridSplitter changed A and the canvas instead)
            Assert.Equal("0;430:A*1;330:B*1", d.Serialize());
            win.Close();
        }

        [AvaloniaFact]
        public void PanesDockIndependently()
        {
            var d = new SideDock(new global::Avalonia.Controls.Border(), null, false, ("A", new global::Avalonia.Controls.Border()), ("B", new global::Avalonia.Controls.Border()));
            Assert.Equal("0;380:A*3/B*2", d.Serialize());
            d.Move(d.Panes[1], -1);                  // B out of the shared column, left of A
            Assert.StartsWith("0;380:B*", d.Serialize());
            d.Move(d.Panes[1], -1);                  // across the canvas
            Assert.StartsWith("1;380:B*", d.Serialize());
            d.Move(d.Panes[0], +1);                  // A is already far right: no change
            Assert.StartsWith("1;380:B*", d.Serialize());
            var d2 = new SideDock(new global::Avalonia.Controls.Border(), d.Serialize(), false, ("A", new global::Avalonia.Controls.Border()), ("B", new global::Avalonia.Controls.Border()));
            Assert.Equal(d.Serialize(), d2.Serialize());
        }

        [AvaloniaFact]
        public void PanesCanBeClosedAndReopened()
        {
            var d = new SideDock(new global::Avalonia.Controls.Border(), null, false, ("A", new global::Avalonia.Controls.Border()), ("B", new global::Avalonia.Controls.Border()));
            d.ClosePane(d.Panes[1]);
            Assert.Equal("0;380:A*3;~B", d.Serialize());
            var d2 = new SideDock(new global::Avalonia.Controls.Border(), d.Serialize(), false, ("A", new global::Avalonia.Controls.Border()), ("B", new global::Avalonia.Controls.Border()));
            Assert.False(d2.Panes[1].IsOpen);
            d2.OpenPane(d2.Panes[1]);
            Assert.True(d2.Panes[1].IsOpen);
            Assert.DoesNotContain("~", d2.Serialize());
            d2.ClosePane(d2.Panes[0]); d2.ClosePane(d2.Panes[1]);
            Assert.False(d2.SideVisible);
            d2.ToggleSide();
            Assert.True(d2.SideVisible);
        }
}
}
