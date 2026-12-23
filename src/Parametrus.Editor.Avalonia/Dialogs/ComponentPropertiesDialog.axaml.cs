// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Parametrus.Core.Nodes;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Name, category, symbol and description of a custom node.</summary>
    public partial class ComponentPropertiesDialog : Window
    {
        private readonly ComponentDefinition _def;
        private bool? _result;

        /// <summary>null = cancelled, otherwise "save in library".</summary>
        public static async Task<bool?> Show(Window owner, ComponentDefinition def, bool saveDefault, bool isNew)
        {
            var d = new ComponentPropertiesDialog(def, saveDefault, isNew);
            await d.ShowDialog(owner);
            return d._result;
        }

        /// <summary>Designer preview with a sample custom node.</summary>
        public ComponentPropertiesDialog() : this(DesignData.Component(), true, true) { }

        public ComponentPropertiesDialog(ComponentDefinition def, bool saveDefault, bool isNew)
        {
            _def = def;
            InitializeComponent();
            ScreenFit.Attach(this);
            Title = isNew ? "Create custom node" : "Custom node properties";
            OkButton.Content = isNew ? "Create" : "OK";
            NameBox.Text = def.Name ?? "";
            CategoryBox.Text = def.Category ?? "";
            GroupBox.Text = def.Subcategory ?? "";
            SymbolBox.Text = def.Symbol ?? "";
            DescriptionBox.Text = def.Description ?? "";

            var ports = new ComponentNode(def);
            PortsText.Text = $"Inputs: {(ports.Inputs.Count == 0 ? "–" : string.Join(", ", ports.Inputs.Select(i => i.Name + (i.IsRequired ? " *" : ""))))}\n" +
                             $"Outputs: {(ports.Outputs.Count == 0 ? "–" : string.Join(", ", ports.Outputs.Select(o => o.Name)))}\n" +
                             "Port names and order can be changed later with “Edit custom node…”.";
            ports.OnRemoved(null);

            SaveBox.Content = "Save in my library (" + ComponentFolders.Personal + ")";
            SaveBox.IsChecked = saveDefault;
            Opened += (s, e) => { NameBox.Focus(); NameBox.SelectAll(); };
        }

        private void OnOk(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(NameBox.Text)) { NameBox.Focus(); return; }
            _def.Name = NameBox.Text.Trim();
            _def.Category = string.IsNullOrWhiteSpace(CategoryBox.Text) ? "Custom" : CategoryBox.Text.Trim();
            _def.Subcategory = (GroupBox.Text ?? "").Trim();
            _def.Symbol = (SymbolBox.Text ?? "").Trim();
            _def.Description = (DescriptionBox.Text ?? "").Trim();
            _result = SaveBox.IsChecked == true;
            Close();
        }

        private void OnCancel(object sender, RoutedEventArgs e) => Close();
    }
}
