// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Parametrus.Core.Graph;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Small modal dialogs and the node search, shared by the main window and the custom node editor.</summary>
    public static class Dialogs
    {
        /// <summary>Node search (AddNodeWindow); the chosen node is added at <paramref name="world"/>.</summary>
        public static void AddNode(Window owner, GraphCanvas canvas, Point world, Action<string> status = null) =>
            new AddNodeWindow(canvas, world, status).ShowDialog(owner);

        public static async Task EditText(Window owner, string title, string text, Action<string> apply)
        {
            var multi = title.Contains("per line") || title == "Text";
            var box = new TextBox { Text = text, Width = 420, AcceptsReturn = multi, Height = multi ? 200 : double.NaN, TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap };
            var res = await Dialog(owner, title, box, new[] { "OK", "Cancel" }, () => box.Focus());
            if (res == 0) apply(box.Text ?? "");
        }

        /// <summary>Message with OK; <paramref name="autoCloseMs"/> &gt; 0 closes it by itself after that time.</summary>
        public static Task<int> Info(Window owner, string title, string text, int autoCloseMs = 0) =>
            Dialog(owner, title, new ScrollViewer { MaxHeight = 500, Width = 560, Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap } }, new[] { "OK" }, null, autoCloseMs);

        public static async Task<bool> Ask(Window owner, string title, string text, string yes = "Yes", string no = "No") =>
            await Dialog(owner, title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Width = 460 }, new[] { yes, no }, null) == 0;

        /// <summary>An agent waits this long for the user's answer; then the change is discarded (shorter than the timeout of its call).</summary>
        private const int ConfirmMs = 120000;

        /// <summary>Asks before an agent changes the model in the host program: every change as one line. No answer = discard.</summary>
        public static async Task<bool> ConfirmModelChange(Window owner, Core.Modeling.ModelConfirmation c)
        {
            var panel = new StackPanel { Spacing = 8, Width = 620 };
            panel.Children.Add(new TextBlock
            {
                Text = $"An AI agent wants to change {c.Parts} part(s) in {c.Host}" + (c.Deletes > 0 ? $" and delete {c.Deletes} of them" : "") + ".",
                FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new TextBlock { Text = "Model: " + c.Model, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(c.Reason)) panel.Children.Add(new TextBlock { Text = "Reason given by the agent: " + c.Reason, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new ScrollViewer { MaxHeight = 340, Content = new SelectableTextBlock { Text = string.Join("\n", c.Lines), TextWrapping = TextWrapping.Wrap } });
            panel.Children.Add(new TextBlock { Text = $"The change is one undo step in {c.Host}. Without an answer it is discarded after {ConfirmMs / 1000} seconds.", Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            owner.Activate();
            return await Dialog(owner, "AI agent: change the model", panel, new[] { "Apply", "Discard" }, null, ConfirmMs, defaultButton: -1) == 0;
        }

        /// <summary>Modal dialog; returns the index of the pressed button (-1 when closed).</summary>
        public static async Task<int> Dialog(Window owner, string title, Control content, string[] buttons, Action opened = null, int autoCloseMs = 0, int defaultButton = 0)
        {
            var win = new DialogWindow(title, content, buttons, defaultButton);
            if (opened != null) win.Opened += (s, e) => opened();
            var shown = win.ShowDialog(owner);
            if (autoCloseMs > 0) global::Avalonia.Threading.DispatcherTimer.RunOnce(win.Close, TimeSpan.FromMilliseconds(autoCloseMs));
            await shown;
            return win.Result;
        }
    }
}
