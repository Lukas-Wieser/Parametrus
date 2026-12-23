// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Parametrus.Core.Mcp;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>AI agent &gt; Connect AI agent (MCP): one click per AI program (merged into its configuration file, with backup).</summary>
    public partial class McpInstallView : UserControl
    {
        private const string RootKey = "mcp.root", RootsKey = "mcp.roots", ModeKey = "mcp.mode", ReadOnlyKey = "mcp.readonly", ScriptsKey = "mcp.scripts";
        /// <summary>Setting "mcp.live" ("0" = the agent may not work on the open project; default on) and "mcp.livesolve" ("0" = no solving after an agent change; default on).</summary>
        public const string LiveKey = "mcp.live", LiveSolveKey = "mcp.livesolve";
        public static bool LiveAllowed => AvaloniaEditor.ReadSetting(LiveKey) != "0";
        public static bool LiveSolve => AvaloniaEditor.ReadSetting(LiveSolveKey) != "0";

        /// <summary>Setting "mcp.model": direct model changes by an agent, "confirm" or "direct"; anything else = off (default).</summary>
        public const string ModelKey = "mcp.model";
        private static readonly string[] ModelModes = { "off", "confirm", "direct" };       // order of ModelBox and of ModelChangeMode
        public static Core.Modeling.ModelChangeMode ModelChanges =>
            (Core.Modeling.ModelChangeMode)Math.Max(0, Array.IndexOf(ModelModes, AvaloniaEditor.ReadSetting(ModelKey)));

        /// <summary>The saved settings as <see cref="McpSettings"/> (also used at startup for the automatic connection).</summary>
        public static McpSettings LoadSettings()
        {
            var s = new McpSettings();
            var roots = McpSettings.SplitRoots(AvaloniaEditor.ReadSetting(RootsKey) ?? AvaloniaEditor.ReadSetting(RootKey));
            if (roots.Count == 0 && AvaloniaEditor.ReadSetting(RootsKey) == null && AvaloniaEditor.ReadSetting(RootKey) == null)
                roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            s.Roots.AddRange(roots);
            s.ApplyMode = AvaloniaEditor.ReadSetting(ModeKey) == "direct" ? "direct" : "propose";
            s.ReadOnly = AvaloniaEditor.ReadSetting(ReadOnlyKey) == "1";
            s.AllowScripts = AvaloniaEditor.ReadSetting(ScriptsKey) == "1";
            return s;
        }

        /// <summary>Setting "mcp.autoconnect" = "1": the editor connects detected AI programs and repairs entries that cannot start any more.</summary>
        public const string AutoConnectKey = "mcp.autoconnect";
        /// <summary>The server found next to this program or in the source checkout.</summary>
        private McpLaunch _source;
        /// <summary>What the clients should start (for a source checkout: the copy outside the build folder).</summary>
        private McpLaunch _launch;
        private bool _loading = true;
        private readonly System.Collections.ObjectModel.ObservableCollection<string> _roots = new System.Collections.ObjectModel.ObservableCollection<string>();

        public McpInstallView()
        {
            InitializeComponent();
            _source = McpInstaller.Locate(AppContext.BaseDirectory);
            _launch = McpServerCopy.Expected(_source);
            foreach (var r in LoadSettings().Roots) _roots.Add(r);
            RootList.ItemsSource = _roots;
            LiveBox.IsChecked = LiveAllowed;
            LiveSolveBox.IsChecked = LiveSolve;
            ModelBox.SelectedIndex = (int)ModelChanges;
            LiveSolveBox.IsEnabled = ModelBox.IsEnabled = LiveAllowed;
            ModeBox.SelectedIndex = AvaloniaEditor.ReadSetting(ModeKey) == "direct" ? 1 : 0;
            ReadOnlyBox.IsChecked = AvaloniaEditor.ReadSetting(ReadOnlyKey) == "1";
            ScriptsBox.IsChecked = AvaloniaEditor.ReadSetting(ScriptsKey) == "1";
            AutoConnectBox.IsChecked = AvaloniaEditor.ReadSetting(AutoConnectKey) == "1";
            AutoConnectBox.IsCheckedChanged += async (s, e) =>
            {
                if (_loading) return;
                AvaloniaEditor.WriteSetting(AutoConnectKey, AutoConnectBox.IsChecked == true ? "1" : "0");
                // switching it on connects right away
                if (AutoConnectBox.IsChecked == true && _launch.Found)
                {
                    if (!await Prepare()) return;
                    var r = McpInstaller.AutoConnect(_launch, Settings);
                    MessageText.Text = r.Count == 0 ? "Nothing to do: every AI program found here is connected." : string.Join("\n", r.Select(x => x.Message));
                    Refresh();
                }
            };
            _roots.CollectionChanged += (s, e) => Changed();
            LiveBox.IsCheckedChanged += (s, e) => { LiveSolveBox.IsEnabled = ModelBox.IsEnabled = LiveBox.IsChecked == true; Changed(); };
            LiveSolveBox.IsCheckedChanged += (s, e) => Changed();
            ModelBox.SelectionChanged += (s, e) => Changed();
            ModeBox.SelectionChanged += (s, e) => Changed();
            ReadOnlyBox.IsCheckedChanged += (s, e) => Changed();
            ScriptsBox.IsCheckedChanged += (s, e) => Changed();
            _loading = false;
            if (_launch.Found) ServerText.Text = "MCP server: " + string.Join(" ", new[] { _launch.Command }.Concat(_launch.Args))
                + (McpServerCopy.BuildDll(_source) is string built ? "\nA copy of the build in " + Path.GetDirectoryName(built) + ", replaced only by a build that starts." : "");
            else ServerText.Text = "The MCP server (parametrus-mcp) was not found next to this program. Use the release package, or build src/Parametrus.Mcp.";
            Refresh();
        }

        /// <summary>What the user chose.</summary>
        public McpSettings Settings
        {
            get
            {
                var s = new McpSettings
                {
                    ApplyMode = ModeBox.SelectedIndex == 1 ? "direct" : "propose",
                    ReadOnly = ReadOnlyBox.IsChecked == true,
                    AllowScripts = ScriptsBox.IsChecked == true,
                };
                s.Roots.AddRange(_roots);
                return s;
            }
        }

        private void Changed()
        {
            if (_loading) return;
            var s = Settings;
            AvaloniaEditor.WriteSetting(RootsKey, McpSettings.JoinRoots(s.Roots));
            AvaloniaEditor.WriteSetting(LiveKey, LiveBox.IsChecked == true ? "1" : "0");
            AvaloniaEditor.WriteSetting(LiveSolveKey, LiveSolveBox.IsChecked == true ? "1" : "0");
            AvaloniaEditor.WriteSetting(ModelKey, ModelModes[Math.Max(0, ModelBox.SelectedIndex)]);
            AvaloniaEditor.WriteSetting(ModeKey, s.ApplyMode);
            AvaloniaEditor.WriteSetting(ReadOnlyKey, s.ReadOnly ? "1" : "0");
            AvaloniaEditor.WriteSetting(ScriptsKey, s.AllowScripts ? "1" : "0");
            Refresh();
        }

        /// <summary>Rows of the programs with their state; the JSON for other programs.</summary>
        private void Refresh()
        {
            ClientList.Children.Clear();
            foreach (var c in McpInstaller.Clients())
            {
                var status = McpInstaller.Status(c, _launch);
                var broken = McpInstaller.Broken(c);
                string text = broken != null ? "cannot start (" + broken + ") - update" : status == McpStatus.Installed ? "connected" : status == McpStatus.Outdated ? "connected to another file - update" :
                              status == McpStatus.Unreadable ? "settings file is not valid JSON" : c.Detected ? "not connected" : "not found on this computer";
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
                var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                name.Children.Add(new TextBlock { Text = c.Name, FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
                name.Children.Add(new TextBlock { Text = text + (c.Note != null && status != McpStatus.Installed ? " - " + c.Note : ""), FontSize = 11, Opacity = 0.75, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap });
                ToolTip.SetTip(name, c.ConfigPath);
                row.Children.Add(name);
                var connect = new Button { Content = status == McpStatus.Installed || status == McpStatus.Outdated ? "Update" : "Connect", Tag = c, IsEnabled = _launch.Found && status != McpStatus.Unreadable };
                connect.Click += OnConnect;
                Grid.SetColumn(connect, 1);
                row.Children.Add(connect);
                var remove = new Button { Content = "Remove", Tag = c, IsEnabled = status == McpStatus.Installed || status == McpStatus.Outdated };
                remove.Click += OnRemove;
                Grid.SetColumn(remove, 2);
                row.Children.Add(remove);
                ClientList.Children.Add(row);
            }
            SnippetBox.Text = _launch.Found ? McpInstaller.Snippet(_launch, Settings) : "";
        }

        /// <summary>Tests the server (and refreshes the copy of a build); false and the reason in the message line when it does not start.</summary>
        private async System.Threading.Tasks.Task<bool> Prepare()
        {
            MessageText.Text = "Testing the server…";
            var source = _source;
            var p = await System.Threading.Tasks.Task.Run(() => McpServerCopy.Prepare(source));
            MessageText.Text = p.Problem ?? "";
            if (p.Launch.Found) _launch = p.Launch;
            return p.Launch.Found;
        }

        private async void OnConnect(object sender, RoutedEventArgs e)
        {
            var c = (McpClient)((Button)sender).Tag;
            var s = Settings;
            var missing = s.Roots.FirstOrDefault(r => !Directory.Exists(r));
            if (missing != null) { MessageText.Text = "The folder does not exist: " + missing; return; }
            if (!await Prepare()) return;
            var note = MessageText.Text;
            var r = McpInstaller.Install(c, _launch, s);
            MessageText.Text = (note.Length > 0 ? note + "\n" : "") + r.Message + (r.Ok ? "\nRestart " + c.Name + " now - it connects to Parametrus only after a restart." : "");
            Refresh();
        }

        private void OnRemove(object sender, RoutedEventArgs e)
        {
            var r = McpInstaller.Remove((McpClient)((Button)sender).Tag);
            MessageText.Text = r.Message;
            Refresh();
        }

        private async void OnBrowse(object sender, RoutedEventArgs e)
        {
            var top = TopLevel.GetTopLevel(this);
            if (top == null) return;
            var f = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folders the agent may use", AllowMultiple = true });
            foreach (var path in f.Select(x => x.TryGetLocalPath()).Where(x => x != null))
                if (!_roots.Any(r => string.Equals(r, path, StringComparison.OrdinalIgnoreCase))) _roots.Add(path);
        }

        private void OnRemoveRoot(object sender, RoutedEventArgs e)
        {
            if (RootList.SelectedItem is string r) _roots.Remove(r);
        }

        private async void OnCopySnippet(object sender, RoutedEventArgs e)
        {
            if (_launch.Found && await Prepare()) await Copy(SnippetBox.Text);
        }

        private async void OnCopyCommand(object sender, RoutedEventArgs e)
        {
            if (_launch.Found && await Prepare()) await Copy(McpInstaller.ClaudeCodeCommand(_launch, Settings));
        }

        private async System.Threading.Tasks.Task Copy(string text)
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb != null && !string.IsNullOrEmpty(text)) { await cb.SetTextAsync(text); MessageText.Text = "Copied."; }
        }
    }
}
