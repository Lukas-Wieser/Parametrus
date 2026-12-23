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
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;

namespace Parametrus.Core.Nodes
{
    /// <summary>Base for parameter nodes: one tree input (with persistent data) passed through to one output.</summary>
    public abstract class ParamNode : Node
    {
        protected abstract Type ValueType { get; }
        protected virtual string ValueName => "Value";

        /// <summary>Primitive parameters are shown compact (symbol and name) by default.</summary>
        public override int DefaultCollapse => 1;

        protected override void DefinePorts()
        {
            AddInput(ValueType, ValueName, ValueName.Substring(0, 1), "Values (connected or stored)", Access.Tree, null, optional: true);
            AddOutput(ValueType, ValueName, ValueName.Substring(0, 1), "Values", Access.Tree);
        }

        protected override void Solve(SolveAccess da)
        {
            var tree = da.GetTree(0);
            var conv = new DataTree();
            foreach (var kv in tree)
            {
                var b = conv.EnsureBranch(kv.Key);
                foreach (var o in kv.Value)
                {
                    if (o == null) { b.Add(null); continue; }
                    if (ValueConverter.TryConvert(o, ValueType, out var c)) b.Add(c);
                    else da.Warn($"Cannot convert {ValueConverter.Describe(o)} to {ValueType.Name}.");
                }
            }
            da.SetTree(0, conv);
        }
    }

    [Node("core.param.data", "Data", "Params", "Primitive", Description = "Generic data container / relay.", Keywords = "relay object")]
    public sealed class DataParamNode : ParamNode { protected override Type ValueType => typeof(object); protected override string ValueName => "Data"; }

    [Node("core.param.number", "Number", "Params", "Primitive", Description = "Floating point numbers.", Keywords = "double float")]
    public sealed class NumberParamNode : ParamNode { protected override Type ValueType => typeof(double); protected override string ValueName => "Number"; }

    [Node("core.param.integer", "Integer", "Params", "Primitive", Description = "Integer numbers.", Keywords = "int")]
    public sealed class IntegerParamNode : ParamNode { protected override Type ValueType => typeof(int); protected override string ValueName => "Integer"; }

    [Node("core.param.text", "Text", "Params", "Primitive", Description = "Text values.", Keywords = "string")]
    public sealed class TextParamNode : ParamNode { protected override Type ValueType => typeof(string); protected override string ValueName => "Text"; }

    [Node("core.param.boolean", "Boolean", "Params", "Primitive", Description = "True/False values.", Keywords = "bool")]
    public sealed class BooleanParamNode : ParamNode { protected override Type ValueType => typeof(bool); protected override string ValueName => "Boolean"; }

    [Node("core.param.point", "Point", "Params", "Geometry", Description = "3D points.", Keywords = "xyz")]
    public sealed class PointParamNode : ParamNode { protected override Type ValueType => typeof(Point3); protected override string ValueName => "Point"; }

    [Node("core.param.vector", "Vector", "Params", "Geometry", Description = "3D vectors.")]
    public sealed class VectorParamNode : ParamNode { protected override Type ValueType => typeof(Vector3); protected override string ValueName => "Vector"; }

    [Node("core.param.interval", "Domain", "Params", "Primitive", Description = "Numeric intervals (min to max).", Keywords = "interval range")]
    public sealed class IntervalParamNode : ParamNode { protected override Type ValueType => typeof(Interval); protected override string ValueName => "Domain"; }

    // ------------------------------------------------------------------ interactive inputs

    [Node("core.input.slider", "Slider", "Params", "Input", Description = "Numeric slider.", Keywords = "number value")]
    public sealed class SliderNode : Node
    {
        public double Min { get; set; } = 0;
        public double Max { get; set; } = 100;
        public int Decimals { get; set; } = 0;
        /// <summary>Dragging the slider in the editor sets the value when the mouse button is released (false: while dragging).</summary>
        public bool ApplyOnRelease { get; set; }
        private double _value = 10;

        public double Value
        {
            get => _value;
            set
            {
                var v = Coerce(value);
                if (Math.Abs(v - _value) < 1e-12) return;
                _value = v;
                Expire();
            }
        }

        /// <summary>The value the slider takes for <paramref name="value"/>: inside Min/Max, rounded to <see cref="Decimals"/>.</summary>
        public double Coerce(double value) => Math.Round(Math.Max(Min, Math.Min(Max, value)), Math.Max(0, Math.Min(10, Decimals)));

        protected override void DefinePorts() => AddOutput<double>("Value", "V", "Slider value");

        protected override void Solve(SolveAccess da)
        {
            if (Decimals == 0) da.Set(0, (int)Math.Round(_value)); else da.Set(0, _value);
        }

        public override void WriteState(IDictionary<string, string> s)
        {
            s["min"] = Min.ToString("R", CultureInfo.InvariantCulture);
            s["max"] = Max.ToString("R", CultureInfo.InvariantCulture);
            s["decimals"] = Decimals.ToString(CultureInfo.InvariantCulture);
            s["value"] = _value.ToString("R", CultureInfo.InvariantCulture);
            if (ApplyOnRelease) s["onrelease"] = "1";      // only when set: older files stay unchanged
        }

        public override void ReadState(IReadOnlyDictionary<string, string> s)
        {
            if (s.TryGetValue("min", out var a)) Min = double.Parse(a, CultureInfo.InvariantCulture);
            if (s.TryGetValue("max", out var b)) Max = double.Parse(b, CultureInfo.InvariantCulture);
            if (s.TryGetValue("decimals", out var d)) Decimals = int.Parse(d, CultureInfo.InvariantCulture);
            if (s.TryGetValue("value", out var v)) _value = double.Parse(v, CultureInfo.InvariantCulture);
            ApplyOnRelease = s.TryGetValue("onrelease", out var r) && r == "1";
        }
    }

    [Node("core.input.toggle", "Toggle", "Params", "Input", Description = "Boolean switch.", Keywords = "bool switch true false")]
    public sealed class ToggleNode : Node
    {
        private bool _value;
        public bool Value { get => _value; set { if (_value != value) { _value = value; Expire(); } } }

        protected override void DefinePorts() => AddOutput<bool>("Value", "B", "Toggle state");
        protected override void Solve(SolveAccess da) => da.Set(0, _value);
        public override void WriteState(IDictionary<string, string> s) => s["value"] = _value ? "1" : "0";
        public override void ReadState(IReadOnlyDictionary<string, string> s) { if (s.TryGetValue("value", out var v)) _value = v == "1"; }
    }

    /// <summary>Outputs True during one solution after it was pressed, then False.</summary>
    [Node("core.input.button", "Button", "Params", "Input", Description = "Outputs True for one solution when pressed.", Keywords = "trigger run bake")]
    public sealed class ButtonNode : Node
    {
        private bool _pressed;
        protected override void DefinePorts() => AddOutput<bool>("Value", "B", "True while the solution was triggered by the button");

        public void Press()
        {
            _pressed = true;
            ExpireAndRequestSolve();
        }

        protected override void Solve(SolveAccess da) => da.Set(0, _pressed);

        protected override void AfterSolve()
        {
            if (!_pressed) return;
            _pressed = false;
            // reset with a follow-up solution
            Expire();
            Graph?.RequestSolve();
        }
    }

    [Node("core.input.textbox", "Text Box", "Params", "Input", Description = "Text input / data viewer. When connected it shows incoming data, otherwise every line is an item.", Keywords = "text note viewer comment //")]
    public sealed class PanelNode : Node
    {
        private string _text = "";
        public string Text { get => _text; set { if (_text != value) { _text = value ?? ""; Expire(); } } }

        /// <summary>When true the whole text is one item instead of one item per line.</summary>
        public bool Multiline { get; set; }

        /// <summary>Size of the text box in the editor.</summary>
        public double BoxWidth { get; set; } = 220;
        public double BoxHeight { get; set; } = 120;

        /// <summary>Text shown in the editor (incoming data or own text).</summary>
        public string DisplayText { get; private set; } = "";

        protected override void DefinePorts()
        {
            AddInput<object>("Input", "In", "Data to display", Access.Tree, optional: true);
            AddOutput<object>("Output", "Out", "Panel content", Access.Tree);
        }

        protected override void Solve(SolveAccess da)
        {
            if (da.IsConnected(0))
            {
                var t = da.GetTree(0);
                DisplayText = t.BranchCount == 1 && t.Paths[0] == DataPath.Root
                    ? string.Join(Environment.NewLine, t.AllData().Select(DisplayFormatter.Format))
                    : t.ToDisplayString(200, 200);
                da.SetTree(0, t);
                return;
            }
            DisplayText = _text;
            if (Multiline) { da.SetTree(0, DataTree.FromItem(_text)); return; }
            var lines = _text.Replace("\r\n", "\n").Split('\n');
            da.SetTree(0, DataTree.FromList(lines.Where((l, i) => !(i == lines.Length - 1 && l.Length == 0)).ToList()));
        }

        public override void WriteState(IDictionary<string, string> s)
        {
            s["text"] = _text;
            s["multiline"] = Multiline ? "1" : "0";
            s["w"] = BoxWidth.ToString("0", CultureInfo.InvariantCulture);
            s["h"] = BoxHeight.ToString("0", CultureInfo.InvariantCulture);
        }

        public override void ReadState(IReadOnlyDictionary<string, string> s)
        {
            if (s.TryGetValue("text", out var t)) _text = t;
            if (s.TryGetValue("multiline", out var m)) Multiline = m == "1";
            if (s.TryGetValue("w", out var w) && double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var wv)) BoxWidth = Math.Max(80, wv);
            if (s.TryGetValue("h", out var h) && double.TryParse(h, NumberStyles.Float, CultureInfo.InvariantCulture, out var hv)) BoxHeight = Math.Max(20, hv);
        }
    }

    [Node("core.input.valuepicker", "Value Picker", "Params", "Input", Description = "Pick one value from a list of named options (Name=Value per line).", Keywords = "dropdown enum list choice")]
    public class ValuePickerNode : Node
    {
        /// <summary>True for preset pickers (e.g. Tekla position values): the items are fixed and not saved.</summary>
        public virtual bool FixedItems => false;

        /// <summary>Replaces the items (for preset pickers).</summary>
        protected void SetItems(params string[] nameEqualsValue) { ItemsText = string.Join("\n", nameEqualsValue); }

        public List<KeyValuePair<string, string>> Items { get; } = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("One", "1"),
            new KeyValuePair<string, string>("Two", "2"),
            new KeyValuePair<string, string>("Three", "3"),
        };

        private int _selected;
        public int SelectedIndex
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; Expire(); } }
        }

        protected override void DefinePorts() => AddOutput<object>("Value", "V", "Selected value");

        protected override void Solve(SolveAccess da)
        {
            if (Items.Count == 0) { da.Warn("No items defined."); return; }
            var item = Items[Math.Max(0, Math.Min(Items.Count - 1, _selected))];
            if (double.TryParse(item.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) da.Set(0, d);
            else if (item.Value.StartsWith("{") && item.Value.EndsWith("}") && Point3.TryParse(item.Value, out var v)) da.Set(0, new Vector3(v.X, v.Y, v.Z));
            else da.Set(0, item.Value);
        }

        /// <summary>Items as editable text, one "Name=Value" per line.</summary>
        public string ItemsText
        {
            get => string.Join(Environment.NewLine, Items.Select(i => i.Key == i.Value ? i.Key : $"{i.Key}={i.Value}"));
            set
            {
                Items.Clear();
                foreach (var line in (value ?? "").Replace("\r\n", "\n").Split('\n'))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var idx = line.IndexOf('=');
                    if (idx < 0) Items.Add(new KeyValuePair<string, string>(line.Trim(), line.Trim()));
                    else Items.Add(new KeyValuePair<string, string>(line.Substring(0, idx).Trim(), line.Substring(idx + 1).Trim()));
                }
                Expire();
            }
        }

        public override void WriteState(IDictionary<string, string> s)
        {
            if (!FixedItems) s["items"] = ItemsText;
            s["selected"] = _selected.ToString(CultureInfo.InvariantCulture);
        }

        public override void ReadState(IReadOnlyDictionary<string, string> s)
        {
            if (!FixedItems && s.TryGetValue("items", out var it)) ItemsText = it;
            if (s.TryGetValue("selected", out var sel)) _selected = int.Parse(sel, CultureInfo.InvariantCulture);
        }
    }
}
