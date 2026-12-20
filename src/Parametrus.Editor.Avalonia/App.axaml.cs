// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Parametrus.Editor.Avalonia.Themes;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>The editor application (App.axaml): start window or main window, --screenshot.</summary>
    internal sealed partial class EditorApplication : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
            EditorTheme.Attach(this, Styles.OfType<ParametrusTheme>().First());
            ColorSettings.Load();
        }

#if HOTAVALONIA_ENABLE
        /// <summary>Hot reload (Debug): App.axaml was loaded again – publish the Parametrus colours and sizes again.</summary>
        [HotAvalonia.AvaloniaHotReload]
        private void OnHotReload() => EditorTheme.Reapply(Styles.OfType<ParametrusTheme>().First());
#endif

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                if (AvaloniaEditor.Hosts != null && AvaloniaEditor.ActiveHost == null)
                {
                    // combined app without a chosen host: start window
                    var picker = new HostPickerWindow(AvaloniaEditor.Hosts, AvaloniaEditor.ReadSetting("host"), chosen =>
                    {
                        AvaloniaEditor.Activate(chosen);
                        var main = OpenMain(desktop);
                        main.Show();
                    });
                    desktop.MainWindow = picker;
                    desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
                    base.OnFrameworkInitializationCompleted();
                    return;
                }
                OpenMain(desktop);
            }
            base.OnFrameworkInitializationCompleted();
        }

        private static MainWindow OpenMain(IClassicDesktopStyleApplicationLifetime desktop)
        {
            {
                var win = new MainWindow();
                desktop.MainWindow = win;
                if (AvaloniaEditor.ScreenshotFile == null) win.StartLiveService();
                if (AvaloniaEditor.StartFile != null)
                {
                    bool ask = AvaloniaEditor.ScreenshotFile == null;
                    if (AvaloniaEditor.StartFile.EndsWith(".gh", StringComparison.OrdinalIgnoreCase)) win.Opened += (s, e) => _ = win.ImportGhFile(AvaloniaEditor.StartFile, ask);
                    else win.Opened += (s, e) => _ = win.OpenFile(AvaloniaEditor.StartFile, askModelWriters: ask);
                }
                if (AvaloniaEditor.ScreenshotFile != null && !string.IsNullOrEmpty(Parametrus.Core.Compat.LegacyNames.Env("PARAMETRUS_SCREENSHOT_TAB")))
                    win.Opened += (s, e) => win.Ribbon.Select(Parametrus.Core.Compat.LegacyNames.Env("PARAMETRUS_SCREENSHOT_TAB"));     // ribbon tab shown in the picture
                if (AvaloniaEditor.ScreenshotFile != null)
                    win.Opened += (s, e) => DispatcherTimer.RunOnce(() =>
                    {
                        try { win.SaveScreenshot(AvaloniaEditor.ScreenshotFile); Console.WriteLine("Screenshot: " + AvaloniaEditor.ScreenshotFile); }
                        catch (Exception ex) { Console.Error.WriteLine("Screenshot failed: " + ex); }
                        desktop.Shutdown();
                    }, TimeSpan.FromMilliseconds(int.TryParse(Parametrus.Core.Compat.LegacyNames.Env("PARAMETRUS_SCREENSHOT_DELAY"), out var ms) ? ms : 1500));
                return win;
            }
        }
    }
}
