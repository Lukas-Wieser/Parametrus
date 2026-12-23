// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using Avalonia.Controls;
using Avalonia.Media;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Generic modal dialog: <see cref="Dialogs.Dialog"/> fills content and buttons; <see cref="Result"/> = index of the pressed button (-1 = closed).</summary>
    public partial class DialogWindow : Window
    {
        public int Result { get; private set; } = -1;
        private readonly Control _content;
        private readonly string[] _buttons;

        /// <summary>Designer preview: sample text with OK / Cancel.</summary>
        public DialogWindow() : this("Parametrus", new TextBlock { Text = "Save the changes to the current graph?", TextWrapping = TextWrapping.Wrap, Width = 460 }, new[] { "Save", "Discard", "Cancel" }) { }

        public DialogWindow(string title, Control content, string[] buttons)
        {
            _content = content;
            _buttons = buttons;
            InitializeComponent();
            Title = title;
            Setup();
            ScreenFit.Attach(this);
        }

        private void Setup()
        {
            if (_content.Parent is ContentControl old) old.Content = null;
            Body.Content = _content;
            for (int i = 0; i < _buttons.Length; i++)
            {
                var idx = i;
                var b = new Button { Content = _buttons[i], IsDefault = i == 0 && !(_content is TextBox tb && tb.AcceptsReturn), IsCancel = i == _buttons.Length - 1 && _buttons.Length > 1 };
                b.Click += (s, e) => { Result = idx; Close(); };
                ButtonBar.Children.Add(b);
            }
        }

#if HOTAVALONIA_ENABLE
        [HotAvalonia.AvaloniaHotReload]
        private void OnHotReload() { InitializeComponent(false); Setup(); }
#endif
    }
}
