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
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using Parametrus.Core.Graph;
using Parametrus.Scripting;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Code editor for a script node (C# or Python): code with highlighting, inputs/outputs, compile check.</summary>
    public sealed class ScriptEditorWindow : Window
    {
        private readonly TextEditor _editor = new TextEditor();
        private readonly ScriptNodeBase _node;
        private readonly List<ScriptParam> _ins, _outs;
        private readonly StackPanel _inRows = new StackPanel { Spacing = 3 }, _outRows = new StackPanel { Spacing = 3 };
        private readonly StackPanel _errors = new StackPanel { Spacing = 2 };
        private readonly TextBlock _signature = new TextBlock { Foreground = EditorTheme.TextDim, FontFamily = Mono, FontSize = 11, Margin = new Thickness(4, 8, 8, 4), TextTrimming = TextTrimming.CharacterEllipsis };
        private static readonly FontFamily Mono = new FontFamily("DejaVu Sans Mono, Consolas, Menlo, monospace");

        /// <summary>code, inputs, outputs</summary>
        public event Action<string, List<ScriptParam>, List<ScriptParam>> Applied;

        public ScriptEditorWindow(ScriptNodeBase node)
        {
            _node = node;
            Title = $"{node.Language} Script – {node.DisplayName}";
            Width = 1100; Height = 720;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ScreenFit.Attach(this);
            Background = EditorTheme.Panel;
            Icon = AvaloniaEditor.Icon();

            _ins = node.InputDefs.Select(p => p.Clone()).ToList();
            _outs = node.OutputDefs.Select(p => p.Clone()).ToList();

            _editor.Text = node.Code;
            _editor.FontFamily = Mono;
            _editor.FontSize = 13;
            _editor.ShowLineNumbers = true;
            _editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition(node.HighlightingName);
            _editor.Options.ConvertTabsToSpaces = true;
            _editor.Options.IndentationSize = 4;
            _editor.Background = Brushes.White;
            _editor.Foreground = Brushes.Black;
            _editor.LineNumbersForeground = Brushes.Gray;
            _editor.Padding = new Thickness(4);

            var ports = new StackPanel { Spacing = 4 };
            ports.Children.Add(Header("Inputs"));
            ports.Children.Add(_inRows);
            ports.Children.Add(AddButton(_ins, _inRows, "x"));
            ports.Children.Add(Header("Outputs"));
            ports.Children.Add(_outRows);
            ports.Children.Add(AddButton(_outs, _outRows, "result"));
            ports.Children.Add(new TextBlock
            {
                Foreground = EditorTheme.TextDim, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 10, 0, 0),
                Text = node.EditorHelp,
            });
            var left = new ScrollViewer { Width = 360, Margin = new Thickness(8, 8, 4, 8), Content = ports };
            RebuildRows(_ins, _inRows);
            RebuildRows(_outs, _outRows);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 6, Margin = new Thickness(0, 6, 8, 8) };
            void B(string text, string tip, Action a) { var b = new Button { Content = text }; ToolTip.SetTip(b, tip); b.Click += (s, e) => a(); buttons.Children.Add(b); }
            B("Check (F5)", "Check the code and show errors without closing", () => Check());
            B("Apply", "Apply to the node and run", () => Apply(false));
            B("OK", "Apply and close (Ctrl+Enter)", () => Apply(true));
            B("Cancel", "Discard changes", Close);

            var right = new DockPanel { Margin = new Thickness(4, 0, 0, 0) };
            DockPanel.SetDock(_signature, Dock.Top);
            right.Children.Add(_signature);
            DockPanel.SetDock(buttons, Dock.Bottom);
            right.Children.Add(buttons);
            var errScroll = new ScrollViewer { Height = 110, Content = _errors, Background = EditorTheme.WidgetBack, Margin = new Thickness(0, 0, 8, 0) };
            DockPanel.SetDock(errScroll, Dock.Bottom);
            right.Children.Add(errScroll);
            right.Children.Add(new Border { Child = _editor, BorderBrush = EditorTheme.NodeBorder, BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 6) });

            var root = new DockPanel();
            DockPanel.SetDock(left, Dock.Left);
            root.Children.Add(left);
            root.Children.Add(right);
            Content = root;

            KeyDown += (s, e) =>
            {
                if (e.Key == Key.F5) { Check(); e.Handled = true; }
                else if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Control) != 0) { Apply(true); e.Handled = true; }
                else if (e.Key == Key.Escape) Close();
            };
            UpdateSignature();
            Opened += (s, e) => { _editor.Focus(); Check(); };
        }

        public string Code { get => _editor.Text; set => _editor.Text = value; }
        public IReadOnlyList<ScriptParam> Inputs => _ins;
        public IReadOnlyList<ScriptParam> Outputs => _outs;

        private static TextBlock Header(string t) => new TextBlock { Text = t, Foreground = EditorTheme.Text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 2) };

        private Control AddButton(List<ScriptParam> items, StackPanel rows, string baseName)
        {
            var b = new Button { Content = "+ Add" };
            b.Click += (s, e) =>
            {
                var n = baseName; int k = 2;
                while (items.Any(i => i.Name == n)) n = baseName + k++;
                items.Add(new ScriptParam { Name = n, Type = "object" });
                RebuildRows(items, rows);
            };
            return b;
        }

        private void RebuildRows(List<ScriptParam> items, StackPanel rows)
        {
            rows.Children.Clear();
            foreach (var p in items.ToList())
            {
                var prm = p;
                var name = new TextBox { Text = prm.Name, Width = 100, FontSize = 12 };
                name.TextChanged += (s, e) => { prm.Name = (name.Text ?? "").Trim(); UpdateSignature(); };
                var type = new AutoCompleteBox { Text = prm.Type, Width = 105, FontSize = 12, ItemsSource = ScriptCompiler.TypeAliases, FilterMode = AutoCompleteFilterMode.StartsWith, MinimumPrefixLength = 0 };
                type.TextChanged += (s, e) => { prm.Type = (type.Text ?? "").Trim(); UpdateSignature(); };
                var access = new ComboBox { ItemsSource = Enum.GetValues(typeof(Access)), SelectedItem = prm.Access, Width = 72, FontSize = 12 };
                access.SelectionChanged += (s, e) => { if (access.SelectedItem is Access a) { prm.Access = a; UpdateSignature(); } };
                Button Small(string t, string tip, Action a) { var b = new Button { Content = t, Padding = new Thickness(5, 1), FontSize = 11 }; ToolTip.SetTip(b, tip); b.Click += (s, e) => a(); return b; }
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
                row.Children.Add(name);
                row.Children.Add(type);
                row.Children.Add(access);
                row.Children.Add(Small("▲", "Move up", () => Move(items, rows, prm, -1)));
                row.Children.Add(Small("▼", "Move down", () => Move(items, rows, prm, 1)));
                row.Children.Add(Small("✕", "Remove", () => { items.Remove(prm); RebuildRows(items, rows); }));
                rows.Children.Add(row);
            }
            UpdateSignature();
        }

        private void Move(List<ScriptParam> items, StackPanel rows, ScriptParam p, int d)
        {
            int i = items.IndexOf(p), j = i + d;
            if (j < 0 || j >= items.Count) return;
            items.RemoveAt(i);
            items.Insert(j, p);
            RebuildRows(items, rows);
        }

        private void UpdateSignature() =>
            _signature.Text = _node.Signature(_ins, _outs);

        private string Validate()
        {
            var names = _ins.Select(i => i.Name).Concat(_outs.Select(o => o.Name)).ToList();
            foreach (var n in names) { var err = _node.ValidateName(n); if (err != null) return err; }
            var dup = names.GroupBy(n => n).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) return $"The name '{dup.Key}' is used twice.";
            var reserved = names.FirstOrDefault(n => _node.ReservedNames.Contains(n));
            if (reserved != null) return $"'{reserved}' is a reserved name ({string.Join(", ", _node.ReservedNames)}).";
            foreach (var p in _ins.Concat(_outs))
                if (p.Access != Access.Tree && ScriptCompiler.ResolveType(p.Type) == null) return $"Unknown type '{p.Type}' ({p.Name}).";
            return null;
        }

        private void Line(string text, IBrush color, int line = 0)
        {
            var tb = new TextBlock { Text = text, Foreground = color, FontFamily = Mono, FontSize = 11.5, Margin = new Thickness(6, 1), TextWrapping = TextWrapping.Wrap };
            if (line > 0)
            {
                ToolTip.SetTip(tb, "Double-click to go to the line");
                tb.DoubleTapped += (s, e) => GoTo(line);
            }
            _errors.Children.Add(tb);
        }

        /// <summary>Compiles and lists errors/warnings; true when it compiles.</summary>
        public bool Check()
        {
            _errors.Children.Clear();
            var v = Validate();
            if (v != null) { Line(v, EditorTheme.Error); return false; }
            var res = _node.Check(_editor.Text, _ins, _outs);
            foreach (var d in res.Diagnostics.OrderBy(d => d.IsError ? 0 : 1).ThenBy(d => d.Line))
                Line((d.Line > 0 ? $"Line {d.Line}, col {d.Column}: " : "") + d.Message, d.IsError ? EditorTheme.Error : EditorTheme.Warning, d.Line);
            if (res.Ok && !res.Diagnostics.Any()) Line(_node is PythonScriptNode ? "✓ No syntax errors." : "✓ Compiled without errors.", EditorTheme.PortOut);
            return res.Ok;
        }

        private void GoTo(int line)
        {
            if (line < 1 || line > _editor.Document.LineCount) return;
            var l = _editor.Document.GetLineByNumber(line);
            _editor.Select(l.Offset, l.Length);
            _editor.ScrollToLine(line);
            _editor.Focus();
        }

        /// <summary>Applies code and ports to the node (broken code is allowed, errors also show on the node).</summary>
        public bool Apply(bool close)
        {
            var v = Validate();
            if (v != null) { _errors.Children.Clear(); Line(v, EditorTheme.Error); return false; }
            Check();
            Applied?.Invoke(_editor.Text, _ins.Select(p => p.Clone()).ToList(), _outs.Select(p => p.Clone()).ToList());
            if (close) Close();
            return true;
        }
    }
}
