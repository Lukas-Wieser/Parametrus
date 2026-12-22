// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Parametrus.Core.Data;
using Parametrus.Core.Graph;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Info panel: the selected node with its messages, inputs and outputs (each section collapsible).</summary>
    public sealed class InspectorPanel : ScrollViewer
    {
        private readonly StackPanel _inspector = new StackPanel { Margin = new Thickness(8), Spacing = 4 };

        // a subclass gets no theme of its own: use the ScrollViewer template (else no scrolling at all)
        protected override Type StyleKeyOverride => typeof(ScrollViewer);

        public InspectorPanel()
        {
            Content = _inspector;
            Background = EditorTheme.Panel;
        }

        // data trees: all branches folded or all open (the switch), single branches flipped by a click
        private const string CollapseSetting = "infoCollapseTrees";
        private static bool? _collapseTrees;
        private static readonly HashSet<string> _flippedBranches = new HashSet<string>();
        private const int MaxBranches = 100, MaxItems = 20, MaxChars = 1500;

        private static bool CollapseTrees
        {
            get => _collapseTrees ?? (_collapseTrees = AvaloniaEditor.ReadSetting(CollapseSetting) == "1").Value;
            set
            {
                _collapseTrees = value;
                _flippedBranches.Clear();
                AvaloniaEditor.WriteSetting(CollapseSetting, value ? "1" : "0");
            }
        }

        public void Update(GraphCanvas canvas)
        {
            var _canvas = canvas;
            _inspector.Children.Clear();
            var sel = _canvas.Selection.ToList();
            if (sel.Count != 1)
            {
                _inspector.Children.Add(Head(sel.Count == 0 ? "Nothing selected" : $"{sel.Count} nodes selected"));
                _inspector.Children.Add(Dim($"{_canvas.Graph.Nodes.Count} nodes, {_canvas.Graph.Wires.Count()} wires"));
                return;
            }
            var n = sel[0];
            _inspector.Children.Add(Head(n.DisplayName));
            if (n.Info != null) _inspector.Children.Add(Dim($"{n.Info.Category} › {n.Info.Subcategory}  ·  {n.Info.Id}"));
            if (!string.IsNullOrEmpty(n.Info?.Description)) _inspector.Children.Add(new TextBlock { Text = n.Info.Description, TextWrapping = TextWrapping.Wrap, Foreground = EditorTheme.TextDim, FontSize = 11 });
            if (n.Messages.Count > 0)
            {
                int err = n.Messages.Count(m => m.Level == MessageLevel.Error), warn = n.Messages.Count(m => m.Level == MessageLevel.Warning);
                var title = err > 0 ? $"Errors ({err})" + (warn > 0 ? $", warnings ({warn})" : "") : warn > 0 ? $"Warnings ({warn})" : $"Messages ({n.Messages.Count})";
                // one selectable block for all messages, so several lines can be marked and copied at once
                var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = EditorTheme.TextDim };
                for (int i = 0; i < n.Messages.Count; i++)
                {
                    var m = n.Messages[i];
                    if (i > 0) text.Inlines.Add(new LineBreak());
                    text.Inlines.Add(new Run(m.Text) { Foreground = m.Level == MessageLevel.Error ? EditorTheme.Error : m.Level == MessageLevel.Warning ? EditorTheme.Warning : EditorTheme.TextDim });
                }
                var all = string.Join(Environment.NewLine, n.Messages.Select(m => m.Text));
                _inspector.Children.Add(Section(title, _messagesOpen, v => _messagesOpen = v, new Control[] { text },
                    err > 0 ? EditorTheme.Error : warn > 0 ? EditorTheme.Warning : null, CopyButton(() => all, "Copy all messages to the clipboard")));
            }
            if (n.Inputs.Count > 0 || n.Outputs.Count > 0)
            {
                var collapse = new CheckBox { Content = "Collapse data trees", IsChecked = CollapseTrees, FontSize = 11, Foreground = EditorTheme.Text, MinHeight = 0, Margin = new Thickness(0, 4, 0, 0) };
                ToolTip.SetTip(collapse, "Show only the branches of the data; click a branch to open it");
                collapse.IsCheckedChanged += (s, e) =>
                {
                    CollapseTrees = collapse.IsChecked == true;
                    Update(canvas);
                };
                _inspector.Children.Add(collapse);
            }
            if (n.Inputs.Count > 0)
                _inspector.Children.Add(Section($"Inputs ({n.Inputs.Count})", _inputsOpen, v => _inputsOpen = v, n.Inputs.Select(ip =>
                {
                    // the data the node actually got: from the wires, the stored value or the default
                    var stored = ip.PersistentData != null && !ip.PersistentData.IsEmpty;
                    var data = ip.CollectedData != null && !ip.CollectedData.IsEmpty ? ip.CollectedData : stored ? ip.PersistentData : null;
                    var source = ip.IsConnected
                        ? "from " + string.Join(", ", ip.Sources.Select(o => (o.Owner?.DisplayName ?? "?") + "." + o.DisplayName))
                        : stored ? "stored value" : ip.DefaultValue != null ? "default" : "";
                    var val = data != null ? "" : !ip.IsConnected && ip.DefaultValue != null ? DisplayFormatter.Format(ip.DefaultValue) : "–";
                    return Port("in:" + n.Id + ":" + ip.Name, ip.DisplayName, data, source, val, ip.Description);
                })));
            if (n.Outputs.Count > 0)
                _inspector.Children.Add(Section($"Outputs ({n.Outputs.Count})", _outputsOpen, v => _outputsOpen = v,
                    n.Outputs.Select(op => Port("out:" + n.Id + ":" + op.Name, op.DisplayName, op.Data, "", "–", op.Description))));
        }

        // ports the user folded (kept while the program runs)
        private static readonly HashSet<string> _closedPorts = new HashSet<string>();

        /// <summary>One port: name with item count, foldable; the data below (<paramref name="value"/> if there is no data).</summary>
        private static Control Port(string key, string name, DataTree data, string source, string value, string tip)
        {
            bool open = !_closedPorts.Contains(key);
            var body = new StackPanel { IsVisible = open, Margin = new Thickness(12, 0, 0, 2) };
            if (data == null || data.IsEmpty) body.Children.Add(Mono(value));
            else
            {
                foreach (var kv in data.Take(MaxBranches)) body.Children.Add(Branch(key + "|" + kv.Key, kv.Key, kv.Value));
                if (data.BranchCount > MaxBranches) body.Children.Add(Dim($"... ({data.BranchCount - MaxBranches} more branches)"));
            }
            var arrow = new TextBlock { Text = open ? "▾" : "▸", Width = 12, Foreground = EditorTheme.TextDim, FontSize = 11 };
            var count = data == null || data.IsEmpty ? "" : data.BranchCount > 1 ? $"  {data.DataCount} items, {data.BranchCount} branches" : $"  {data.DataCount} item{(data.DataCount == 1 ? "" : "s")}";
            var head = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
            head.Children.Add(arrow);
            head.Children.Add(new TextBlock { Text = name, Foreground = EditorTheme.PortIn, FontSize = 11 });
            head.Children.Add(new TextBlock { Text = count + (source.Length > 0 ? "  ·  " + source : ""), Foreground = EditorTheme.TextDim, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
            head.PointerPressed += (s, e) =>
            {
                body.IsVisible = !body.IsVisible;
                arrow.Text = body.IsVisible ? "▾" : "▸";
                if (body.IsVisible) _closedPorts.Remove(key); else _closedPorts.Add(key);
                e.Handled = true;
            };
            if (!string.IsNullOrEmpty(tip)) ToolTip.SetTip(head, tip);
            return new StackPanel { Children = { head, body } };
        }

        private static bool _inputsOpen = true, _outputsOpen = true, _messagesOpen = true;

        /// <summary>Collapsible inspector section (state kept while the program runs).</summary>
        private static Control Section(string title, bool open, Action<bool> remember, IEnumerable<Control> rows, IBrush titleBrush = null, Control headExtra = null)
        {
            var body = new StackPanel { Spacing = 2, IsVisible = open, Margin = new Thickness(10, 0, 0, 0) };
            foreach (var r in rows) body.Children.Add(r);
            var arrow = new TextBlock { Text = open ? "▾" : "▸", Width = 12, Foreground = EditorTheme.TextDim, FontSize = 12 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
            head.Children.Add(arrow);
            head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 12, Foreground = titleBrush ?? EditorTheme.Text });
            if (headExtra != null) head.Children.Add(headExtra);
            head.PointerPressed += (s, e) =>
            {
                body.IsVisible = !body.IsVisible;
                arrow.Text = body.IsVisible ? "▾" : "▸";
                remember(body.IsVisible);
                e.Handled = true;
            };
            return new StackPanel { Children = { head, body } };
        }

        // two overlapping sheets; a tick after copying
        private static readonly Geometry CopyGeometry = Geometry.Parse("M4,1 H12 V10 H10 V3 H4 Z M1,4 H9 V13 H1 Z");
        private static readonly Geometry DoneGeometry = Geometry.Parse("M1,7 L5,11 L13,2");

        /// <summary>Small icon button that puts the given text on the clipboard.</summary>
        internal static Control CopyButton(Func<string> text, string tip)
        {
            var icon = new global::Avalonia.Controls.Shapes.Path { Data = CopyGeometry, Stroke = EditorTheme.TextDim, StrokeThickness = 1.2, Width = 14, Height = 14, Stretch = Stretch.None };
            var btn = new Border
            {
                Child = icon, Padding = new Thickness(3), Margin = new Thickness(8, -2, 0, 0), CornerRadius = new CornerRadius(3),
                Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(btn, tip);
            btn.PointerEntered += (s, e) => icon.Stroke = EditorTheme.Text;
            btn.PointerExited += (s, e) => icon.Stroke = EditorTheme.TextDim;
            btn.PointerPressed += (s, e) =>
            {
                e.Handled = true; // do not fold the section
                TopLevel.GetTopLevel(btn)?.Clipboard?.SetTextAsync(text());
                icon.Data = DoneGeometry;
                global::Avalonia.Threading.DispatcherTimer.RunOnce(() => icon.Data = CopyGeometry, TimeSpan.FromSeconds(1.2));
            };
            return btn;
        }

        /// <summary>One branch of a data tree: path with item count, foldable; its items below.</summary>
        private static Control Branch(string key, DataPath path, List<object> items)
        {
            var body = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
            var arrow = new TextBlock { Width = 12, Foreground = EditorTheme.TextDim, FontSize = 11 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
            head.Children.Add(arrow);
            head.Children.Add(new TextBlock { Text = $"{path} ({items.Count})", Foreground = EditorTheme.TextDim, FontSize = 11, FontFamily = new FontFamily("monospace") });
            void Show(bool open)
            {
                // the items are only formatted when the branch is opened
                if (open && body.Children.Count == 0 && items.Count > 0) body.Children.Add(Mono(Items(items)));
                body.IsVisible = open;
                arrow.Text = open ? "▾" : "▸";
            }
            Show(CollapseTrees == _flippedBranches.Contains(key));
            head.PointerPressed += (s, e) =>
            {
                Show(!body.IsVisible);
                if (body.IsVisible == CollapseTrees) _flippedBranches.Add(key); else _flippedBranches.Remove(key);
                e.Handled = true;
            };
            return new StackPanel { Children = { head, body } };
        }

        private static string Items(List<object> items)
        {
            var lines = items.Take(MaxItems).Select((o, i) => $"{i}: {(o == null ? "<null>" : DisplayFormatter.Format(o))}").ToList();
            if (items.Count > MaxItems) lines.Add($"... ({items.Count - MaxItems} more)");
            var s = string.Join("\n", lines);
            return s.Length > MaxChars ? s.Substring(0, MaxChars) + "…" : s;
        }

        private static SelectableTextBlock Mono(string t) => new SelectableTextBlock { Text = t, Foreground = EditorTheme.Text, FontSize = 11, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("monospace") };

        private static TextBlock Head(string t, double size = 14) => new TextBlock { Text = t, FontWeight = FontWeight.SemiBold, FontSize = size, Foreground = EditorTheme.Text, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        private static TextBlock Dim(string t) => new TextBlock { Text = t, Foreground = EditorTheme.TextDim, FontSize = 11, TextWrapping = TextWrapping.Wrap };
    }
}
