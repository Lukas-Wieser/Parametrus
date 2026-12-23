// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Parametrus.Core.Graph;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Node search: adds the chosen node to <see cref="GraphCanvas"/> at a world position.</summary>
    public partial class AddNodeWindow : Window
    {
        private readonly GraphCanvas _canvas;
        private readonly Point _world;
        private readonly Action<string> _status;
        private List<NodeInfo> _items = new List<NodeInfo>();
        /// <summary>Quick entry ("-5", "* 2", "&gt; 10" …): operator node with B set to the number; first item of the list.</summary>
        private QuickOp _quick;
        /// <summary>Quick entry of a number ("15", "0&lt;15&lt;50"): slider with that value.</summary>
        private QuickSlider _slider;

        /// <summary>Designer preview with the standard nodes.</summary>
        public AddNodeWindow() : this(null, default, null) { DesignData.EnsureLibraries(); Fill(); }

        public AddNodeWindow(GraphCanvas canvas, Point world, Action<string> status)
        {
            _canvas = canvas;
            _world = world;
            _status = status;
            InitializeComponent();
            Search.TextChanged += (s, e) => Fill();
            Search.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Accept(); e.Handled = true; }
                else if (e.Key == Key.Escape) Close();
                else if (e.Key == Key.Down && Results.SelectedIndex < _items.Count - 1) { Results.SelectedIndex++; Results.ScrollIntoView(Results.SelectedIndex); e.Handled = true; }
                else if (e.Key == Key.Up && Results.SelectedIndex > 0) { Results.SelectedIndex--; Results.ScrollIntoView(Results.SelectedIndex); e.Handled = true; }
            };
            Results.Tapped += (s, e) => { if ((e.Source as global::Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>() != null) Accept(place: true); };
            Opened += (s, e) => Search.Focus();
            if (canvas != null) Fill();
        }

        private void Fill()
        {
            var q = Search.Text ?? "";
            _quick = QuickOp.Parse(q);
            _slider = QuickSlider.Parse(q);
            // "//" = text box (the rest is its text); "-5" offers Subtract first and the slider second
            _items = _quick != null || _slider != null ? new[] { _quick?.Info, _slider?.Info }.Where(i => i != null).ToList()
                    : (q.TrimStart().StartsWith("//") ? NodeRegistry.All.Where(i => i.Id == "core.input.textbox")
                    : q.Trim().Length == 0 ? NodeRegistry.All.Where(i => !i.Hidden).OrderBy(i => i.Category).ThenBy(i => i.Subcategory).ThenBy(i => i.Name)
                    : NodeRegistry.Search(q)).Take(200).ToList();
            Results.ItemsSource = _items.Select((i, k) => new AddNodeEntry(i, QuickTitle(i, k) ?? $"{i.Name}    ·  {i.Category} › {i.Subcategory}")).ToList();
            if (_items.Count > 0) Results.SelectedIndex = 0;
        }

        private string QuickTitle(NodeInfo info, int index) =>
            index == 0 && _quick != null ? _quick.Title : _slider != null && info == _slider.Info ? _slider.Title : null;

        /// <summary>What the typed text sets on the new node of row <paramref name="index"/>.</summary>
        private Action<Node> Setup(int index)
        {
            var quick = index == 0 ? _quick : null;
            var slider = _slider != null && _items[index] == _slider.Info ? _slider : null;
            var q = (Search.Text ?? "").TrimStart();
            return n =>
            {
                if (quick != null) quick.Apply(n);
                else if (slider != null) slider.Apply(n);
                else if (n is Parametrus.Core.Nodes.PanelNode p && q.StartsWith("//") && q.Length > 2) p.Text = q.Substring(2).Trim();
            };
        }

        /// <summary>Enter adds the node at the position the search was opened for; a click on a row (<paramref name="place"/>) hangs it at the mouse pointer.</summary>
        private void Accept(bool place = false)
        {
            var i = Results.SelectedIndex;
            if (i < 0 || i >= _items.Count || _canvas == null) return;
            var setup = Setup(i);
            Close();
            if (place)
            {
                _canvas.BeginPlace(_items[i], setup);
                return;
            }
            var n = _canvas.AddNode(_items[i], _world);
            if (n == null) { _status?.Invoke($"'{_items[i].Name}' could not be created"); return; }
            setup(n);
            _canvas.MarkChanged();
        }
    }

    /// <summary>Row of the node search: node icon and text.</summary>
    public sealed class AddNodeEntry
    {
        public AddNodeEntry(NodeInfo info, string title) { Info = info; Title = title; }
        public NodeInfo Info { get; }
        public string Title { get; }
        public override string ToString() => Title;
    }

    /// <summary>
    /// Quick entry in the node search: an operator followed by a number creates the operator node with input B set to
    /// that number and B renamed to it ("-5" = Subtract, B = 5, label "5"). Operators: + - * / ^ % and the comparisons
    /// &lt; &gt; &lt;= &gt;= = == != (Compare node).
    /// </summary>
    public sealed class QuickOp
    {
        private static readonly (string Op, string Id, string Sign)[] Ops =
        {
            ("<=", "std.logic.compare", "≤"), (">=", "std.logic.compare", "≥"), ("!=", "std.logic.compare", "≠"), ("==", "std.logic.compare", "="),
            ("<", "std.logic.compare", "<"), (">", "std.logic.compare", ">"), ("=", "std.logic.compare", "="), ("≠", "std.logic.compare", "≠"),
            ("≤", "std.logic.compare", "≤"), ("≥", "std.logic.compare", "≥"),
            ("+", "std.math.add", "+"), ("-", "std.math.subtract", "−"), ("−", "std.math.subtract", "−"), ("*", "std.math.multiply", "×"),
            ("×", "std.math.multiply", "×"), ("/", "std.math.divide", "÷"), ("÷", "std.math.divide", "÷"), ("^", "std.math.power", "^"), ("%", "std.math.modulo", "%"),
        };

        public NodeInfo Info { get; private set; }
        public double Value { get; private set; }
        /// <summary>The number as typed (label of input B).</summary>
        public string Text { get; private set; }
        public string Sign { get; private set; }
        public string Title => $"{Info.Name}    ·  A {Sign} {Text}";

        public static QuickOp Parse(string query)
        {
            var q = (query ?? "").Trim();
            foreach (var (op, id, sign) in Ops)
            {
                if (!q.StartsWith(op, StringComparison.Ordinal)) continue;
                var num = q.Substring(op.Length).Trim().Replace(',', '.');
                if (num.Length == 0 || !double.TryParse(num, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
                var info = NodeRegistry.All.FirstOrDefault(i => i.Id == id);
                return info == null ? null : new QuickOp { Info = info, Value = v, Text = num, Sign = sign };
            }
            return null;
        }

        /// <summary>Sets input B of the new node to the number and names it after the number.</summary>
        public void Apply(Node n)
        {
            var b = n.Inputs.FirstOrDefault(p => p.Name == "B") ?? (n.Inputs.Count > 1 ? n.Inputs[1] : null);
            if (b == null) return;
            b.SetPersistentValue(Value);
            b.Label = Text;
        }
    }

    /// <summary>
    /// A number typed in the node search creates a slider, similar to Grasshopper: "15" (range 0 … 100),
    /// "0&lt;15&lt;50" (min &lt; value &lt; max) or "0..50" (value = min). The decimals are taken from the input ("2.50" = 2).
    /// </summary>
    public sealed class QuickSlider
    {
        private const string Num = @"([+-]?(?:\d+(?:[.,]\d+)?|[.,]\d+))";
        private static readonly Regex Single = new Regex("^" + Num + "$");
        private static readonly Regex Between = new Regex("^" + Num + @"\s*<\s*" + Num + @"\s*<\s*" + Num + "$");
        private static readonly Regex Span = new Regex("^" + Num + @"\s*\.\.\s*" + Num + "$");

        public double Value { get; private set; }
        public double Min { get; private set; }
        public double Max { get; private set; }
        public int Decimals { get; private set; }
        /// <summary>Min and max were typed (not derived from the value).</summary>
        public bool IsRange { get; private set; }
        public NodeInfo Info => NodeRegistry.All.FirstOrDefault(i => i.Id == "core.input.slider");
        public string Title => $"Slider    ·  {Text(Value)}   ({Text(Min)} … {Text(Max)})";
        private string Text(double v) => v.ToString("F" + Decimals, CultureInfo.InvariantCulture);

        public static QuickSlider Parse(string query)
        {
            var q = (query ?? "").Trim();
            var single = Single.Match(q);
            if (single.Success)
            {
                var s = new QuickSlider();
                if (!s.Read(single.Groups[1].Value, out var v)) return null;
                // the next power of ten above the number, on both sides of zero for negative numbers
                double max = s.Decimals > 0 ? 1 : 10;
                while (max <= Math.Abs(v)) max *= 10;
                s.Value = v; s.Max = max; s.Min = v < 0 ? -max : 0;
                return s;
            }
            var between = Between.Match(q);
            var span = between.Success ? between : Span.Match(q);
            if (!span.Success) return null;
            var r = new QuickSlider { IsRange = true };
            var nums = new double[span.Groups.Count - 1];
            for (int i = 0; i < nums.Length; i++)
                if (!r.Read(span.Groups[i + 1].Value, out nums[i])) return null;
            r.Min = nums[0]; r.Max = nums[nums.Length - 1];
            r.Value = between.Success ? nums[1] : nums[0];
            return r.Max > r.Min && r.Value >= r.Min && r.Value <= r.Max ? r : null;
        }

        private bool Read(string text, out double value)
        {
            text = text.Replace(',', '.');
            var dot = text.IndexOf('.');
            if (dot >= 0) Decimals = Math.Max(Decimals, Math.Min(10, text.Length - dot - 1));
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && Math.Abs(value) <= 1e15;
        }

        public void Apply(Node n)
        {
            if (!(n is Parametrus.Core.Nodes.SliderNode s)) return;
            s.Decimals = Decimals;
            s.Min = Min;
            s.Max = Max;
            s.Value = Value;
            s.Expire();
        }
    }
}
