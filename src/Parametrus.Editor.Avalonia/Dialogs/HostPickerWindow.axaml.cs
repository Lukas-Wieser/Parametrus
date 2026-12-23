// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>One button of the start window.</summary>
    public sealed class HostChoice
    {
        public HostOption Option { get; set; }
        public string Id => Option?.Id;
        public string Title => Option?.Title;
        /// <summary>Description, or why the host cannot be used here.</summary>
        public string Text => Option?.Unavailable ?? Option?.Description;
        public bool IsAvailable => Option?.Unavailable == null;
        /// <summary>The host chosen last time (framed, focused: Enter starts it).</summary>
        public bool IsLast { get; set; }
        /// <summary>Ticked: Parametrus works with this program. Several can be ticked (all are connected at once).</summary>
        public bool IsSelected { get; set; }
    }

    /// <summary>Data of the start window (parameterless constructor = sample hosts for the designer).</summary>
    public sealed class HostPickerModel
    {
        public List<HostChoice> Hosts { get; } = new List<HostChoice>();

        public HostPickerModel() : this(DesignData.Hosts, "freecad") { }

        public HostPickerModel(IEnumerable<HostOption> hosts, string last)
        {
            // last = ids of the last start, comma separated
            var ids = (last ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            foreach (var h in hosts)
            {
                bool was = h.Unavailable == null && ids.Any(i => string.Equals(h.Id, i, StringComparison.OrdinalIgnoreCase));
                Hosts.Add(new HostChoice { Option = h, IsLast = was, IsSelected = was });
            }
        }
    }

    /// <summary>Start window of the combined app: choose the host program.</summary>
    public partial class HostPickerWindow : Window
    {
        private readonly Action<IReadOnlyList<HostOption>> _chosen;
        private readonly HostPickerModel _model;

        public HostPickerWindow() : this(DesignData.Hosts, "freecad", null) { }

        public HostPickerWindow(IEnumerable<HostOption> hosts, string last, Action<IReadOnlyList<HostOption>> chosen)
        {
            _chosen = chosen;
            InitializeComponent();
            ScreenFit.Attach(this);
            Icon = AvaloniaEditor.Icon();
            _model = new HostPickerModel(hosts, last);
            DataContext = _model;
            Opened += (s, e) =>
            {
                // Enter = last choice
                this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "StartButton")?.Focus();
            };
        }

        /// <summary>Start button (or Enter): the ticked programs; none ticked = the one framed as last choice.</summary>
        private void OnStartClick(object sender, RoutedEventArgs e)
        {
            var chosen = _model.Hosts.Where(h => h.IsSelected && h.IsAvailable).Select(h => h.Option).ToList();
            if (chosen.Count == 0) return;
            _chosen?.Invoke(chosen);
            Close();
        }
    }
}
