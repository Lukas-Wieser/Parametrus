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
    /// <summary>Help &gt; Connect AI agent (MCP): one click per AI program (merged into its configuration file, with backup).</summary>
    public partial class McpInstallView : UserControl
    {
        private const string RootKey = "mcp.root", ModeKey = "mcp.mode", ReadOnlyKey = "mcp.readonly", ScriptsKey = "mcp.scripts";
        /// <summary>Setting "mcp.autoconnect" = "1": the editor connects detected AI programs and repairs outdated entries at start.</summary>
        public const string AutoConnectKey = "mcp.autoconnect";
        private McpLaunch _launch;
        private bool _loading = true;

        public McpInstallView()
        {
            InitializeComponent();
            _launch = McpInstaller.Locate(AppContext.BaseDirectory);
            RootBox.Text = AvaloniaEditor.ReadSetting(RootKey) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            ModeBox.SelectedIndex = AvaloniaEditor.ReadSetting(ModeKey) == "direct" ? 1 : 0;
            ReadOnlyBox.IsChecked = AvaloniaEditor.ReadSetting(ReadOnlyKey) == "1";
            ScriptsBox.IsChecked = AvaloniaEditor.ReadSetting(ScriptsKey) == "1";
            AutoConnectBox.IsChecked = AvaloniaEditor.ReadSetting(AutoConnectKey) == "1";
            AutoConnectBox.IsCheckedChanged += (s, e) =>
            {
                if (_loading) return;
                AvaloniaEditor.WriteSetting(AutoConnectKey, AutoConnectBox.IsChecked == true ? "1" : "0");
                // switching it on connects right away
                if (AutoConnectBox.IsChecked == true && _launch.Found)
                {
                    var r = McpInstaller.AutoConnect(_launch, Settings);
                    MessageText.Text = r.Count == 0 ? "Nothing to do: every AI program found here is connected." : string.Join("\n", r.Select(x => x.Message));
                    Refresh();
                }
            };
            RootBox.TextChanged += (s, e) => Changed();
            ModeBox.SelectionChanged += (s, e) => Changed();
            ReadOnlyBox.IsCheckedChanged += (s, e) => Changed();
            ScriptsBox.IsCheckedChanged += (s, e) => Changed();
            _loading = false;
            if (_launch.Found) ServerText.Text = "MCP server: " + string.Join(" ", new[] { _launch.Command }.Concat(_launch.Args));
            else ServerText.Text = "The MCP server (parametrus-mcp) was not found next to this program. Use the release package, or build src/Parametrus.Mcp.";
            Refresh();
        }

        /// <summary>What the user chose.</summary>
        public McpSettings Settings => new McpSettings
        {
            Root = string.IsNullOrWhiteSpace(RootBox.Text) ? null : RootBox.Text.Trim(),
            ApplyMode = ModeBox.SelectedIndex == 1 ? "direct" : "propose",
            ReadOnly = ReadOnlyBox.IsChecked == true,
            AllowScripts = ScriptsBox.IsChecked == true,
        };

        private void Changed()
        {
            if (_loading) return;
            var s = Settings;
            AvaloniaEditor.WriteSetting(RootKey, s.Root ?? "");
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
                string text = status == McpStatus.Installed ? "connected" : status == McpStatus.Outdated ? "connected to another file - update" :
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

        private void OnConnect(object sender, RoutedEventArgs e)
        {
            var c = (McpClient)((Button)sender).Tag;
            var s = Settings;
            if (!string.IsNullOrEmpty(s.Root) && !Directory.Exists(s.Root)) { MessageText.Text = "The folder does not exist: " + s.Root; return; }
            var r = McpInstaller.Install(c, _launch, s);
            MessageText.Text = r.Message + (r.Ok ? "\nRestart " + c.Name + " now - it connects to Parametrus only after a restart." : "");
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
            var f = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder the agent may use", AllowMultiple = false });
            var path = f.FirstOrDefault()?.TryGetLocalPath();
            if (path != null) RootBox.Text = path;
        }

        private async void OnCopySnippet(object sender, RoutedEventArgs e) => await Copy(SnippetBox.Text);

        private async void OnCopyCommand(object sender, RoutedEventArgs e) =>
            await Copy(_launch.Found ? McpInstaller.ClaudeCodeCommand(_launch, Settings) : "");

        private async System.Threading.Tasks.Task Copy(string text)
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb != null && !string.IsNullOrEmpty(text)) { await cb.SetTextAsync(text); MessageText.Text = "Copied."; }
        }
    }
}
