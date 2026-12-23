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
        public static async Task<Core.Modeling.ModelAnswer> ConfirmModelChange(Window owner, Core.Modeling.ModelConfirmation c)
        {
            var panel = new StackPanel { Spacing = 8, Width = 620 };
            panel.Children.Add(new TextBlock
            {
                Text = c.Deletes == c.Parts ? $"An AI agent wants to delete {c.Parts} part(s) in {c.Host}."
                    : $"An AI agent wants to change {c.Parts} part(s) in {c.Host}" + (c.Deletes > 0 ? $", {c.Deletes} of them will be deleted" : "") + ".",
                FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new TextBlock { Text = "Model: " + c.Model, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(c.Reason)) panel.Children.Add(new TextBlock { Text = "Reason given by the agent: " + c.Reason, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new ScrollViewer { MaxHeight = 340, Content = new SelectableTextBlock { Text = string.Join("\n", c.Lines), TextWrapping = TextWrapping.Wrap } });
            if (c.FollowUps != null) panel.Children.Add(new TextBlock
            {
                Text = $"\"Allow this request\" writes these changes and lets the agent {c.FollowUps} parts of this model without asking again while it finishes the request: for {Core.Modeling.ModelActions.ApprovalMinutes} minutes and at most {Core.Modeling.ModelActions.ApprovalParts} parts. Deleting is always asked again. A click in the status bar ends it.",
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new TextBlock { Text = $"The change is one undo step in {c.Host}. Without an answer it is discarded after {ConfirmMs / 1000} seconds.", Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            owner.Activate();
            var buttons = c.FollowUps != null ? new[] { "Allow this request", "Only this change", "Discard" } : new[] { "Apply", "Discard" };
            var pressed = await Dialog(owner, "AI agent: change the model", panel, buttons, null, ConfirmMs, defaultButton: -1);
            if (pressed < 0 || pressed == buttons.Length - 1) return Core.Modeling.ModelAnswer.Discard;
            return c.FollowUps != null && pressed == 0 ? Core.Modeling.ModelAnswer.Request : Core.Modeling.ModelAnswer.Once;
        }

        /// <summary>Asks before YOLO mode is switched on for a project and the models open with it.</summary>
        public static async Task<bool> ConfirmYolo(Window owner, string project, IEnumerable<string> models, bool lasting)
        {
            var panel = new StackPanel { Spacing = 8, Width = 620 };
            void Add(string text, bool strong = false) => panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = strong ? FontWeight.SemiBold : FontWeight.Normal });
            Add("The AI agent may then do everything in this project and model without asking, including deleting parts and large changes.", true);
            Add("Project: " + project + "\n" + string.Join("\n", models));
            Add("It applies only to this project together with this model. " + (lasting ? "It stays on after a restart until you switch it off." : "Project or model was never saved, so it ends when Parametrus closes.")
                + " The status bar shows it; one click there switches it off.");
            Add("Still protected: parts made by a graph stay locked, every change is one undo step in the program and is logged. Script nodes written by the agent and solving a graph that writes to the model still need you.");
            Add("The AI program has its own questions. In Claude Desktop set the Parametrus tools to \"Always allow\"; it may still ask once per deletion.");
            return await Dialog(owner, "YOLO mode", panel, new[] { "Switch on YOLO mode", "Cancel" }, defaultButton: -1) == 0;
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
