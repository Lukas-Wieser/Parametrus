// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parametrus.Core.Modeling;
using Xunit;

namespace Parametrus.Editor.Avalonia.Tests
{
    public class ModelChangeTests
    {
        private static readonly ModelConfirmation Change = new ModelConfirmation
        {
            Host = "FreeCAD", Model = "/projects/hall.FCStd", Reason = "beams too weak", Parts = 2, Deletes = 1,
            Lines = new[] { "beam HEA200 'Beam HEA200' [Member]: profile HEA200 → HEA240", "delete plate PL10 'Plate' [Structure]" },
        };

        [AvaloniaTheory]
        [InlineData("Apply", true)]
        [InlineData("Discard", false)]
        [InlineData(null, false)]
        public async Task Only_the_apply_button_confirms(string button, bool expected)
        {
            var owner = new Window { Width = 900, Height = 700 };
            owner.Show();
            try
            {
                var answer = Dialogs.ConfirmModelChange(owner, Change);
                Dispatcher.UIThread.RunJobs();
                var win = owner.OwnedWindows.OfType<DialogWindow>().Single();
                var buttons = win.GetVisualDescendants().OfType<Button>().Where(b => b.Content is string).ToList();
                Assert.DoesNotContain(buttons, b => b.IsDefault);                            // Enter must not confirm by accident
                Assert.Equal("Discard", (string)buttons.Single(b => b.IsCancel).Content);
                var dir = System.Environment.GetEnvironmentVariable("PARAMETRUS_TEST_SHOTS");
                if (dir != null) win.CaptureRenderedFrame().Save(System.IO.Path.Combine(dir, "model-change-dialog.png"));
                if (button == null) win.Close();
                else buttons.Single(b => (string)b.Content == button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(expected, await answer);
            }
            finally { owner.Close(); }
        }

        [AvaloniaFact]
        public async Task Without_the_setting_the_model_is_out_of_reach()
        {
            if (McpInstallView.ModelChanges != ModelChangeMode.Off) return;                  // the developer's own setting
            var win = new MainWindow();
            win.Show();
            try
            {
                var ex = await Assert.ThrowsAsync<ModelActionException>(() => win.ModelActions.Handle(new JsonObject { ["action"] = "get" }));
                Assert.Contains("switched off", ex.Message);
            }
            finally { win.Close(); }
        }
    }
}
