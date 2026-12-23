// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Parametrus.Core.Data;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using Parametrus.Core.Nodes;
using Parametrus.Core.Serialization;
using Parametrus.Scripting;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Main window of the cross-platform editor: menu, node canvas, inspector, status bar (layout: MainWindow.axaml).</summary>
    public partial class MainWindow : Window
    {
        private readonly GraphCanvas _canvas = new GraphCanvas();
        private readonly InspectorPanel _inspector = new InspectorPanel();
        public NodeRibbon Ribbon => RibbonBar;
        private PreviewView _preview;
        private SideDock _dock;
        public SideDock SidePanels => _dock;

        private void ToggleSide() => _dock.ToggleSide();
        private string _file, _suggestedName;

        public MainWindow()
        {
            DesignData.EnsureLibraries();
            InitializeComponent();
            ScreenFit.Attach(this);

            var solveWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            solveWatch.Tick += (s, e) =>
            {
                var secs = (DateTime.UtcNow - _canvas.SolveStarted).TotalSeconds;
                bool show = _canvas.IsSolving && secs > 0.5;
                CancelButton.IsVisible = show;
                if (show) StatusText.Text = $"Solving… {secs:0} s";
            };
            solveWatch.Start();

            // 3D preview above the inspector in a side column (left or right, resizable); each can float in its own window
            _preview = new PreviewView(_canvas);
            _dock = new SideDock(_canvas, AvaloniaEditor.ReadSetting("panelLayout"), AvaloniaEditor.ReadSetting("sidePanel") == "left", ("3D preview", _preview), ("Info", _inspector));
            _dock.LayoutChanged += () => { AvaloniaEditor.WriteSetting("panelLayout", _dock.Serialize()); SyncPaneItems(); };
            AddHandler(KeyDownEvent, (s, e) => { if (e.Key == Key.Escape && _canvas.IsSolving) { _canvas.CancelSolve(); e.Handled = true; } }, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control) { RibbonBar.IsVisible = true; RibbonBar.FocusSearch(); e.Handled = true; }
            };

            _canvas.UndoChanged += (s, e) => { UndoItem.IsEnabled = _canvas.CanUndo; RedoItem.IsEnabled = _canvas.CanRedo; };
            ColorSettings.Changed += SyncColorModes;
            Setup();

            _canvas.SelectionChanged += (s, e) => UpdateInspector();
            _canvas.Solved += (s, e) =>
            {
                StatusText.Text = _canvas.LastSolveCancelled ? "Solution cancelled – not all nodes are solved. F5 solves again." : _canvas.LastReport?.ToString() ?? "Solve failed";
                UpdateInspector();
            };
            _canvas.DirtyChanged += (s, e) => UpdateTitle();
            _canvas.AddNodeRequested += p => ShowAddNode(p);
            _canvas.EditTextRequested += (title, text, apply) => _ = EditText(title, text, apply);
            _canvas.StatusMessage += m => StatusText.Text = m;
            _canvas.PlacingChanged += name => StatusText.Text = name == null ? "" : $"Place '{name}': click on the canvas (Shift = place several), Esc or right click = cancel";
            _canvas.AutoSolveChanged += (s, e) => AutoSolveItem.IsChecked = _canvas.AutoSolve;
            _canvas.ComponentEditRequested += cn => _ = ComponentEditing.Edit(this, _canvas, cn);
            try
            {
                var errors = ComponentFolders.Load();
                if (errors.Count > 0) StatusText.Text = "Custom node warnings: " + string.Join(" | ", errors);
            }
            catch (Exception ex) { StatusText.Text = "Custom nodes not loaded: " + ex.Message; }
            Closing += OnClosing;
            KeyDown += OnKey;

            UpdateInspector();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (s, e) => { UpdateHostStatus(); UpdateMcpStatus(); UpdateAgentPass(); };
            timer.Start();
            UpdateMcpStatus();
            Opened += (s, e) => { UpdateHostStatus(); _canvas.Focus(); _ = AutoCheckForUpdate(); AutoConnectAgents(); };
        }

        /// <summary>Why AI agents cannot connect (null = nothing known), shown with the status bar entry.</summary>
        private string _mcpProblem;
        /// <summary>The server passed the start test in this session.</summary>
        private bool _mcpTested;

        /// <summary>
        /// Once per start and off the UI thread, when AI programs are (to be) connected: tests the server, refreshes its copy
        /// outside the build folder, connects the programs (setting "connect automatically") and notes what is wrong.
        /// </summary>
        private void AutoConnectAgents(bool connect = true)
        {
            if (AvaloniaEditor.ScreenshotFile != null) return;
            bool auto = connect && AvaloniaEditor.ReadSetting(McpInstallView.AutoConnectKey) == "1";
            var settings = McpInstallView.LoadSettings();
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (!auto && !Parametrus.Core.Mcp.McpInstaller.AnyEntry()) return;
                    var prepared = Parametrus.Core.Mcp.McpServerCopy.Prepare(Parametrus.Core.Mcp.McpInstaller.Locate(AppContext.BaseDirectory));
                    var r = auto ? Parametrus.Core.Mcp.McpInstaller.AutoConnect(prepared.Launch, settings) : null;
                    var problem = McpProblem(prepared);
                    Dispatcher.UIThread.Post(() =>
                    {
                        _mcpTested = prepared.Problem == null;
                        _mcpProblem = problem;
                        if (r != null && r.Count > 0) StatusText.Text = string.Join(" ", r.Select(x => x.Message));
                        UpdateMcpStatus();
                    });
                }
                catch (Exception) { /* never block the start */ }
            });
        }

        private static string McpProblem(Parametrus.Core.Mcp.McpPrepared prepared)
        {
            var lines = new System.Collections.Generic.List<string>();
            if (prepared.Problem != null) lines.Add("Server: " + prepared.Problem);
            foreach (var c in Parametrus.Core.Mcp.McpInstaller.Clients())
            {
                var broken = Parametrus.Core.Mcp.McpInstaller.Broken(c);
                if (broken != null) lines.Add($"{c.Name}: {broken}. AI agent > Connect AI agent > Update, then restart {c.Name}.");
                else if (prepared.Launch.Found && Parametrus.Core.Mcp.McpInstaller.Status(c, prepared.Launch) == Parametrus.Core.Mcp.McpStatus.Outdated)
                    lines.Add($"{c.Name}: starts another server than this Parametrus. AI agent > Connect AI agent > Update, then restart {c.Name}.");
            }
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }

        /// <summary>After the connect dialog: the entries may have changed (no connecting here, the user may just have removed one).</summary>
        private void RecheckMcp() => AutoConnectAgents(connect: false);

        private Parametrus.Core.Update.UpdateInfo _update;

        private async Task AutoCheckForUpdate()
        {
            SyncUpdateItems();
            if (!UpdateService.AutoCheckDue()) return;
            var (u, _) = await UpdateService.Check(false);   // network errors are silent here (offline use)
            if (u != null) SetUpdate(u);
        }

        private void SetUpdate(Parametrus.Core.Update.UpdateInfo u)
        {
            _update = u;
            UpdateText.Text = $"Update {u.Version} available";
            UpdateText.IsVisible = true;
        }

        private void SyncUpdateItems()
        {
            AutoUpdateItem.IsChecked = UpdateService.AutoCheck;
            ChannelStableItem.IsChecked = UpdateService.Channel == "stable";
            ChannelBetaItem.IsChecked = UpdateService.Channel == "beta";
        }

        private void OnAutoUpdate(object sender, RoutedEventArgs e) { UpdateService.AutoCheck = !UpdateService.AutoCheck; SyncUpdateItems(); }
        private void OnUpdateChannel(object sender, RoutedEventArgs e) { UpdateService.Channel = (string)((MenuItem)sender).Tag; SyncUpdateItems(); }
        private void OnUpdateTextClick(object sender, PointerReleasedEventArgs e) { if (_update != null) _ = ShowUpdate(_update); }

        private async void OnCheckUpdates(object sender, RoutedEventArgs e)
        {
            StatusText.Text = "Checking for updates…";
            var (u, error) = await UpdateService.Check(true);
            StatusText.Text = "";
            if (error != null) { await Info("Updates", "Could not check for updates: " + error); return; }
            if (u == null) { UpdateText.IsVisible = false; await Info("Updates", $"Parametrus {UpdateService.CurrentVersion} is up to date ({UpdateService.Channel} channel)."); return; }
            SetUpdate(u);
            await ShowUpdate(u);
        }

        private async Task ShowUpdate(Parametrus.Core.Update.UpdateInfo u)
        {
            var panel = new StackPanel { Spacing = 8, Width = 560 };
            panel.Children.Add(new TextBlock { Text = $"Parametrus {u.Version}{(u.Prerelease ? " (pre-release)" : "")} is available (installed: {UpdateService.CurrentVersion}).", TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(u.Notes))
                panel.Children.Add(new ScrollViewer { MaxHeight = 320, Content = new SelectableTextBlock { Text = Parametrus.Core.Update.UpdateChecker.MarkdownToText(u.Notes), TextWrapping = TextWrapping.Wrap } });
            panel.Children.Add(new TextBlock { Text = "Download starts in your browser. Close Parametrus, run the installer, then start Parametrus after Tekla.", TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
            var r = await Dialog("Update available", panel, "Download", "Skip this version", "Later");
            if (r == 0) UpdateService.OpenDownload(u);
            else if (r == 1) { UpdateService.Skip(u); UpdateText.IsVisible = false; _update = null; }
        }

        /// <summary>Fills the controls of MainWindow.axaml: canvas and panes, ribbon target, menu state, host menu entries.</summary>
        private void Setup()
        {
            Icon = AvaloniaEditor.Icon();
            RibbonBar.Canvas = _canvas;
            if (_dock.Parent is ContentControl old) old.Content = null;
            MainArea.Content = _dock;
            SidePanelsItem.IsChecked = _dock.SideVisible;
            UndoItem.IsEnabled = _canvas.CanUndo;
            RedoItem.IsEnabled = _canvas.CanRedo;
            AutoSolveItem.IsChecked = _canvas.AutoSolve;
            SyncColorModes();
            AddProjectSettingsMenu();
            AddHostMenu();
            UpdateTitle();
        }

#if HOTAVALONIA_ENABLE
        /// <summary>Hot reload (Debug): the XAML was loaded again – look up the named controls and fill them again.</summary>
        [HotAvalonia.AvaloniaHotReload]
        private void OnHotReload() { InitializeComponent(false); Setup(); }
#endif

        // ------------------------------------------------------------------ menu (MainWindow.axaml)

        private void OnNew(object sender, RoutedEventArgs e) => _ = New();
        private void OnOpen(object sender, RoutedEventArgs e) => _ = Open();
        private void OnSave(object sender, RoutedEventArgs e) => _ = Save(false);
        private void OnSaveAs(object sender, RoutedEventArgs e) => _ = Save(true);
        private void OnImportGh(object sender, RoutedEventArgs e) => _ = ImportGh();
        private void OnExportGh(object sender, RoutedEventArgs e) => _ = ExportGh();
        private void OnExit(object sender, RoutedEventArgs e) => Close();

        private void OnUndo(object sender, RoutedEventArgs e) => _canvas.Undo();
        private void OnRedo(object sender, RoutedEventArgs e) => _canvas.Redo();
        private void OnAddNode(object sender, RoutedEventArgs e) => ShowAddNode(_canvas.ScreenCenterWorld);
        private void OnCopy(object sender, RoutedEventArgs e) => _canvas.Copy();
        private void OnPaste(object sender, RoutedEventArgs e) => _canvas.Paste();
        private void OnDuplicate(object sender, RoutedEventArgs e) => _canvas.Duplicate();
        private void OnDelete(object sender, RoutedEventArgs e) => _canvas.DeleteSelection();
        private void OnSelectAll(object sender, RoutedEventArgs e) => _canvas.SetSelection(_canvas.Graph.Nodes.ToArray());
        private void OnToggleEnabled(object sender, RoutedEventArgs e) => _canvas.SetEnabled(_canvas.Selection.ToList(), _canvas.Selection.Any(n => !n.Enabled));
        private void OnTogglePreview(object sender, RoutedEventArgs e) => _canvas.SetPreview(_canvas.Selection.ToList(), _canvas.Selection.Any(n => !n.Preview));
        private void OnGroup(object sender, RoutedEventArgs e) => _canvas.GroupSelection();
        private void OnAlign(object sender, RoutedEventArgs e)
        {
            if ((sender as MenuItem)?.Tag is string t && Enum.TryParse<GraphCanvas.AlignMode>(t, out var mode)) _canvas.AlignSelection(mode);
        }
        private void OnCreateCustomNode(object sender, RoutedEventArgs e) => _ = ComponentEditing.CreateFromSelection(this, _canvas);
        private void OnEditCustomNode(object sender, RoutedEventArgs e) { if (_canvas.Selection.FirstOrDefault() is ComponentNode cn) _ = ComponentEditing.Edit(this, _canvas, cn); }
        private void OnUnpackCustomNode(object sender, RoutedEventArgs e) { if (_canvas.Selection.FirstOrDefault() is ComponentNode cn) _canvas.Unpack(cn); }
        private void OnExportCustomNode(object sender, RoutedEventArgs e) { if (_canvas.Selection.FirstOrDefault() is ComponentNode cn) _ = ComponentEditing.Export(this, cn.Definition); }
        private void OnEditScript(object sender, RoutedEventArgs e) { if (_canvas.Selection.FirstOrDefault() is ScriptNodeBase sn) _canvas.EditScript(sn); }

        private void OnZoomToFit(object sender, RoutedEventArgs e) => _canvas.ZoomToFit();
        private void OnToggleSide(object sender, RoutedEventArgs e) { ToggleSide(); SidePanelsItem.IsChecked = _dock.SideVisible; }
        private void OnTogglePreviewPane(object sender, RoutedEventArgs e) { _dock.SetPaneOpen(_dock.Panes[0], !_dock.Panes[0].IsOpen); SyncPaneItems(); }
        private void OnToggleInfoPane(object sender, RoutedEventArgs e) { _dock.SetPaneOpen(_dock.Panes[1], !_dock.Panes[1].IsOpen); SyncPaneItems(); }
        private void OnViewOpened(object sender, RoutedEventArgs e) { SyncPaneItems(); SyncStyleItems(); }
        private void SyncPaneItems()
        {
            PreviewPaneItem.IsChecked = _dock.Panes[0].IsOpen;
            InfoPaneItem.IsChecked = _dock.Panes[1].IsOpen;
            SidePanelsItem.IsChecked = _dock.SideVisible;
        }
        private void SyncStyleItems()
        {
            StyleClassicItem.IsChecked = UiSettings.NodeStyle == "Classic";
            CompactRibbonItem.IsChecked = UiSettings.RibbonFontSize <= 11.5;
            StyleFlatItem.IsChecked = UiSettings.NodeStyle == "Flat";
            StyleSoftItem.IsChecked = UiSettings.NodeStyle == "Soft";
            StyleOutlineItem.IsChecked = UiSettings.NodeStyle == "Outline";
        }
        private void OnNodeStyle(object sender, RoutedEventArgs e)
        {
            if ((sender as MenuItem)?.Tag is string s) { UiSettings.SetNodeStyle(s); _canvas.InvalidateVisual(); }
            SyncStyleItems();
        }
        private void OnFloatPreview(object sender, RoutedEventArgs e) => _dock.FloatPane(_dock.Panes[0]);
        private void OnFloatInfo(object sender, RoutedEventArgs e) => _dock.FloatPane(_dock.Panes[1]);
        private void OnResetLayout(object sender, RoutedEventArgs e) => _dock.ResetLayout();
        /// <summary>Compact ribbon: smaller labels and icons (11 / 13); unchecked = the default sizes.</summary>
        private void OnCompactRibbon(object sender, RoutedEventArgs e)
        {
            bool on = UiSettings.RibbonFontSize > 11.5;
            UiSettings.Set(UiSettings.NodeScale, on ? 11 : UiSettings.DefaultRibbonFont, on ? 13 : UiSettings.DefaultRibbonIcon, UiSettings.HeaderFontSize, UiSettings.HeaderIconSize);
            CompactRibbonItem.IsChecked = on;
        }

        private void OnToggleRibbon(object sender, RoutedEventArgs e) { RibbonBar.IsVisible = !RibbonBar.IsVisible; RibbonItem.IsChecked = RibbonBar.IsVisible; }
        private void OnSearchNodes(object sender, RoutedEventArgs e) { RibbonBar.IsVisible = true; RibbonBar.FocusSearch(); }
        private void OnFit3D(object sender, RoutedEventArgs e) => _preview.Surface.Fit();
        private void OnColorMode(object sender, RoutedEventArgs e) { if ((sender as MenuItem)?.Tag is string mode) _ = SetColorMode(mode); }
        private void OnUiSizes(object sender, RoutedEventArgs e) => _ = EditUiSizes();
        private void OnPreviewColors(object sender, RoutedEventArgs e) => _ = EditPreviewColors();

        private void OnAutoSolve(object sender, RoutedEventArgs e) => SetAutoSolve(!_canvas.AutoSolve);
        private void OnRecompute(object sender, RoutedEventArgs e) => _canvas.Recompute();
        private void OnShortcuts(object sender, RoutedEventArgs e) => ShowShortcuts();
        private void OnCancelSolve(object sender, RoutedEventArgs e) => _canvas.CancelSolve();

        private void SyncColorModes()
        {
            DarkModeItem.IsChecked = ColorSettings.Mode == "dark";
            LightModeItem.IsChecked = ColorSettings.Mode == "light";
            UserModeItem.IsChecked = ColorSettings.Mode == "user";
        }

        private static MenuItem M(string header, Action a = null)
        {
            var mi = new MenuItem { Header = header };
            if (a != null) mi.Click += (s, e) => a();
            return mi;
        }

        /// <summary>Project settings dialogs contributed by libraries (stored in the graph's metadata, saved in the .prmtrs file).</summary>
        private void AddProjectSettingsMenu()
        {
            var providers = NodeRegistry.SettingsProviders;
            if (providers.Count == 0) return;
            SolutionMenu.Items.Add(new Separator());
            foreach (var p in providers)
            {
                var prov = p;
                SolutionMenu.Items.Add(M(prov.SettingsTitle, () => _ = EditProjectSettings(prov)));
            }
        }

        private async Task EditProjectSettings(IProjectSettingsProvider prov)
        {
            var meta = _canvas.Graph.Metadata;
            var view = new ProjectSettingsView(prov, meta);
            if (await Dialog(prov.SettingsTitle.TrimEnd('…', '.'), view, "OK", "Cancel") != 0) return;
            var changed = false;
            foreach (var kv in view.Values)
                if (!meta.TryGetValue(kv.Key, out var old) || old != kv.Value) { meta[kv.Key] = kv.Value; changed = true; }
            if (changed) { _canvas.IsDirty = true; _canvas.RequestSolve(); }
        }

        /// <summary>"Blender: _start Blender" inside the "Blender" submenu reads "_Start Blender".</summary>
        private static string CommandHeader(string name, string host)
        {
            if (!name.StartsWith(host + ": ", StringComparison.Ordinal)) return name;
            var s = name.Substring(host.Length + 2);
            var i = s.StartsWith("_", StringComparison.Ordinal) ? 1 : 0;
            return i < s.Length ? s.Substring(0, i) + char.ToUpperInvariant(s[i]) + s.Substring(i + 1) : s;
        }

        /// <summary>Entries of the Solution menu that depend on the host program (run on/off, connection, host commands, host switch).</summary>
        private void AddHostMenu()
        {
            var solve = SolutionMenu;
            var hosts = Hosts.Active;
            if (hosts.Count > 0)
            {
                solve.Items.Add(new Separator());
                solve.Items.Add(M("Run _on for all nodes", () => SetRunAll(true)));
                solve.Items.Add(M("Run o_ff for all nodes", () => SetRunAll(false)));
                solve.Items.Add(new Separator());
                foreach (var host in hosts)
                {
                    // one submenu per host program: its commands and the diagnostics
                    var h = host;
                    var sub = M("_" + h.Name);
                    foreach (var hc in (h as HostAdapterBase)?.Commands ?? Enumerable.Empty<HostCommand>())
                    {
                        var cmd = hc;
                        var mi = M(CommandHeader(cmd.Name, h.Name), () => { var msg = cmd.Execute(); UpdateHostStatus(); if (!string.IsNullOrEmpty(msg)) _ = Dialogs.Info(this, h.AppName, msg, cmd.BriefMessage && msg.StartsWith("Started") ? 3000 : 0); });
                        if (cmd.Description != null) ToolTip.SetTip(mi, cmd.Description);
                        sub.Items.Add(mi);
                    }
                    if (sub.Items.Count > 0) sub.Items.Add(new Separator());
                    sub.Items.Add(M("_Diagnostics…", () => { UpdateHostStatus(); _ = Info($"{h.Name} diagnostics", _hostSummary + "\n\n" + h.Diagnostics()); }));
                    solve.Items.Add(sub);
                }
            }
            if (AvaloniaEditor.Hosts != null)
            {
                solve.Items.Add(new Separator());
                var hostMenu = M("_Host programs");
                foreach (var h in AvaloniaEditor.Hosts)
                {
                    var opt = h;
                    var mi = M(h.Title + (h.Unavailable != null ? " (not available)" : ""), () => _ = ToggleHost(opt));
                    mi.ToggleType = MenuItemToggleType.CheckBox;
                    mi.IsChecked = AvaloniaEditor.ActiveHosts.Contains(h);
                    mi.IsEnabled = h.Unavailable == null;
                    ToolTip.SetTip(mi, h.Unavailable ?? "Tick several to work with them at the same time (Parametrus restarts).");
                    hostMenu.Items.Add(mi);
                }
                solve.Items.Add(hostMenu);
            }
        }

        // ---------------- live access for AI agents (named pipe, see Parametrus.Core.Mcp.LiveEditorServer)

        private Parametrus.Core.Mcp.LiveEditorServer _live;

        /// <summary>Starts the live service: an AI agent (MCP server) can read and change the open project while the editor runs.</summary>
        public void StartLiveService()
        {
            if (_live != null) return;
            _live = new Parametrus.Core.Mcp.LiveEditorServer(new LiveHost(this));
            _live.Start();
            Closed += (s, e) => _live.Dispose();
        }

        private sealed class LiveHost : Parametrus.Core.Mcp.ILiveEditorHost
        {
            private readonly MainWindow _w;
            public LiveHost(MainWindow w) { _w = w; }
            private static T OnUi<T>(Func<T> f) => Dispatcher.UIThread.CheckAccess() ? f() : Dispatcher.UIThread.InvokeAsync(f).GetAwaiter().GetResult();
            public Parametrus.Core.Mcp.LiveDocInfo GetInfo() => OnUi(() => new Parametrus.Core.Mcp.LiveDocInfo
                { Enabled = McpInstallView.LiveAllowed, File = _w._file, Dirty = _w._canvas.IsDirty, Solving = _w._canvas.IsSolving, Yolo = _w.IsYolo });
            public string GetText() => OnUi(() => GraphSerializer.Serialize(_w._canvas.Graph));
            public Parametrus.Core.Mcp.LiveApplyResult Apply(string text, string reason, string expectHash) => OnUi(() => _w.ApplyFromAgent(text, reason, expectHash));
            public JsonObject Layout(JsonObject request) => OnUi(() => _w._canvas.AgentLayout((string)request["text"]));
            public JsonObject Image(JsonObject request) => OnUi(() => _w._canvas.AgentImage(request));
            // runs on the UI thread; the pipe thread waits, also while the user reads the confirmation
            public JsonObject Model(JsonObject request) => Dispatcher.UIThread.InvokeAsync(() => _w.ModelActions.Handle(request)).GetAwaiter().GetResult();
        }

        private Parametrus.Core.Modeling.ModelActions _modelActions;

        /// <summary>Direct model tools of an agent (UI thread): rules in Core, the user's setting, the question and the log here.</summary>
        public Parametrus.Core.Modeling.ModelActions ModelActions => _modelActions ?? (_modelActions = new Parametrus.Core.Modeling.ModelActions
        {
            Hosts = () => Hosts.Active.Where(h => { try { return h is Parametrus.Core.Modeling.IModelHost && h.CheckConnection(out _); } catch { return false; } })
                .Select(h => ((Parametrus.Core.Modeling.IModelHost)h).Model).ToList(),
            Mode = () => McpInstallView.ModelChanges,
            ManagedByGraph = host => Parametrus.Core.Modeling.ModelOwnership.Of(_canvas.Graph, host),
            Busy = () => _canvas.IsSolving,
            Confirm = c => Dialogs.ConfirmModelChange(this, c),
            Yolo = (host, model) => _yolo.Allows(ProjectKey, host, model),
            Log = LogModelChange,
        });

        // ---------------- YOLO mode: the user allows everything for this project and the model open with it

        private readonly Parametrus.Core.Modeling.YoloApprovals _yolo = new Parametrus.Core.Modeling.YoloApprovals(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Parametrus.Core.Compat.LegacyNames.AppFolder, "yolo.json"));
        private string _unsavedProject = NewProjectKey();

        private static string NewProjectKey() => "unsaved project " + Guid.NewGuid().ToString("N");
        private string ProjectKey => _file == null ? _unsavedProject : System.IO.Path.GetFullPath(_file);

        /// <summary>Another graph without a file is open: nothing that was allowed for the one before counts for it.</summary>
        private void NoFile() { _file = null; _unsavedProject = NewProjectKey(); }

        /// <summary>YOLO mode is on for the open project; switching live access or direct model changes off wins over it.</summary>
        public bool IsYolo => _yolo.Of(ProjectKey).Count > 0 && McpInstallView.LiveAllowed && McpInstallView.ModelChanges != Parametrus.Core.Modeling.ModelChangeMode.Off;

        /// <summary>Menu "AI agent": what the agent may do in the model. YOLO belongs to this project, the other levels to all.</summary>
        private async void OnModelLevel(object sender, RoutedEventArgs e)
        {
            var level = (string)((MenuItem)sender).Tag;
            try
            {
                if (level == "yolo") { if (!IsYolo) await StartYolo(); }
                else
                {
                    // every other choice ends YOLO for this project for good, also "Off"
                    AvaloniaEditor.WriteSetting(McpInstallView.ModelKey, level);
                    EndYolo();
                }
            }
            catch (Exception ex) { await Info("YOLO mode", ex.Message); }
            finally { UpdateAgentPass(); }
        }

        private async Task StartYolo()
        {
            if (!McpInstallView.LiveAllowed) { await Info("YOLO mode", "The agent may not work on the open project. Allow that first (Connect AI agent)."); return; }
            var project = ProjectKey;
            var models = ModelActions.Hosts().Select(h => new Parametrus.Core.Modeling.YoloApproval { Project = project, Host = h.HostName, Model = h.ModelName() })
                .Where(a => !string.IsNullOrEmpty(a.Model)).ToList();
            if (models.Count == 0)
            {
                await Info("YOLO mode", "Open the model in Tekla Structures, FreeCAD or Blender first: the approval belongs to this project together with the open model.");
                return;
            }
            if (!await Dialogs.ConfirmYolo(this, _file ?? "not saved yet", models.Select(m => m.Host + ": " + m.Model), models.All(Parametrus.Core.Modeling.YoloApprovals.Lasting))) return;
            if (McpInstallView.ModelChanges == Parametrus.Core.Modeling.ModelChangeMode.Off) AvaloniaEditor.WriteSetting(McpInstallView.ModelKey, "confirm");
            foreach (var m in models) _yolo.Allow(project, m.Host, m.Model);
            StatusText.Text = "YOLO mode is on: the AI agent changes this project and model without asking.";
        }

        private void EndYolo()
        {
            ModelActions.RevokeApproval();
            bool was = _yolo.Of(ProjectKey).Count > 0;
            _yolo.Revoke(ProjectKey);
            if (was) StatusText.Text = "YOLO mode is off.";
        }

        private async void OnAgentPassClick(object sender, PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            e.Handled = true;
            try
            {
                if (IsYolo) EndYolo();
                else { ModelActions.RevokeApproval(); StatusText.Text = "The approval for the request has ended: the AI agent asks again."; }
            }
            catch (Exception ex) { await Info("YOLO mode", "It is off now, but this could not be saved and it would be on again after a restart: " + ex.Message); }
            finally { UpdateAgentPass(); }
        }

        /// <summary>Status bar: what the agent may do without asking right now.</summary>
        internal void UpdateAgentPass()
        {
            var yolo = IsYolo;
            var approval = ModelActions.Approval;
            SyncAgentItems();
            AgentPassText.IsVisible = yolo || approval != null;
            AgentPassText.Foreground = EditorTheme.Warning;
            if (yolo)
            {
                AgentPassText.Text = "● YOLO mode";
                ToolTip.SetTip(AgentPassText, "The AI agent changes this project and its model without asking, deleting included:\n"
                    + string.Join("\n", _yolo.Of(ProjectKey).Select(a => a.Host + ": " + a.Model)) + "\n\nClick to switch it off.");
            }
            else if (approval != null)
            {
                AgentPassText.Text = $"● Request allowed, {Math.Max(1, (int)Math.Ceiling((approval.UntilUtc - DateTime.UtcNow).TotalMinutes))} min";
                ToolTip.SetTip(AgentPassText, $"You allowed the agent to finish one request in {approval.Host} without asking again (never deleting).\n\nClick to end it now.");
            }
        }

        /// <summary>Status line and %AppData%/Parametrus/agent-log/model-yyyyMMdd.jsonl: one line per change with the state before.</summary>
        private void LogModelChange(JsonObject entry)
        {
            UpdateAgentPass();
            var reason = (string)entry["reason"];
            StatusText.Text = $"AI agent changed the {(string)entry["host"]} model" + (string.IsNullOrWhiteSpace(reason) ? "" : " (" + reason + ")")
                + (entry["error"] != null ? " – with an error: " + (string)entry["error"] : "") + $". Undo it in {(string)entry["host"]}.";
            try
            {
                var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Parametrus.Core.Compat.LegacyNames.AppFolder, "agent-log");
                System.IO.Directory.CreateDirectory(dir);
                entry["time"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, $"model-{DateTime.Now:yyyyMMdd}.jsonl"), entry.ToJsonString() + "\n");
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { StatusText.Text += " The log could not be written: " + ex.Message; }
        }

        /// <summary>An agent replaced the open graph (UI thread). Undo (Ctrl+Z) takes it back.</summary>
        public Parametrus.Core.Mcp.LiveApplyResult ApplyFromAgent(string text, string reason, string expectHash)
        {
            if (!McpInstallView.LiveAllowed) return new Parametrus.Core.Mcp.LiveApplyResult { Error = "Live access is switched off in the editor." };
            if (expectHash != null && Parametrus.Core.Mcp.LiveEditor.Hash(GraphSerializer.Serialize(_canvas.Graph)) != expectHash)
                return new Parametrus.Core.Mcp.LiveApplyResult { Error = "The graph in the editor changed since you read it (the user is working in it). Read it again with graph_get and repeat the change." };
            LoadResult res;
            try { res = GraphSerializer.Deserialize(text); }
            catch (Exception ex) { return new Parametrus.Core.Mcp.LiveApplyResult { Error = "The editor could not load the graph: " + ex.Message }; }
            if (res?.Graph == null) return new Parametrus.Core.Mcp.LiveApplyResult { Error = "The editor could not load the graph." };

            // script code the agent wrote or changed does not run before the user allows it (right click > Allow this script to run)
            var oldCode = FindScripts(_canvas.Graph).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Code);
            int blocked = 0;
            foreach (var sn in FindScripts(res.Graph))
                if (!oldCode.TryGetValue(sn.Id, out var c) || c != sn.Code) { sn.Blocked = true; blocked++; }

            int writers = CountModelWriters(res.Graph);
            bool solve = McpInstallView.LiveSolve && writers == 0;
            _canvas.ApplyExternal(res.Graph, solve);
            string why = !McpInstallView.LiveSolve ? "solving after agent changes is off" : writers > 0 ? $"the graph writes to {Hosts.Names}; F5 solves and writes" : null;
            var note = (solve ? "solved in the editor" : "not solved: " + why) + (blocked > 0 ? $"; {blocked} script node(s) blocked until the user allows them" : "");
            StatusText.Text = "AI agent changed the graph" + (string.IsNullOrWhiteSpace(reason) ? "" : " (" + reason + ")") + " – " + note + ". Ctrl+Z undoes it.";
            return new Parametrus.Core.Mcp.LiveApplyResult { Ok = true, Note = note };
        }

        private async void OnConnectAgent(object sender, RoutedEventArgs e)
        {
            await Dialog("Connect AI agent (MCP)", new McpInstallView(), "Close");
            RecheckMcp();
        }

        /// <summary>What the menu shows: the saved settings and, for this project, YOLO.</summary>
        private void OnAgentMenuOpened(object sender, RoutedEventArgs e) => SyncAgentItems();
        private void SyncAgentItems()
        {
            AgentLiveItem.IsChecked = McpInstallView.LiveAllowed;
            AgentSolveItem.IsChecked = McpInstallView.LiveSolve;
            AgentSolveItem.IsEnabled = McpInstallView.LiveAllowed;
            var level = IsYolo ? ModelYoloItem
                : McpInstallView.ModelChanges == Parametrus.Core.Modeling.ModelChangeMode.Off ? ModelOffItem
                : McpInstallView.ModelChanges == Parametrus.Core.Modeling.ModelChangeMode.Direct ? ModelDirectItem : ModelAskItem;
            level.IsChecked = true;
            foreach (var item in new[] { ModelOffItem, ModelAskItem, ModelDirectItem, ModelYoloItem }) item.IsEnabled = McpInstallView.LiveAllowed;
        }
        private void OnAgentLive(object sender, RoutedEventArgs e)
        {
            AvaloniaEditor.WriteSetting(McpInstallView.LiveKey, McpInstallView.LiveAllowed ? "0" : "1");
            SyncAgentItems();
            UpdateAgentPass();
        }
        private void OnAgentSolve(object sender, RoutedEventArgs e)
        {
            AvaloniaEditor.WriteSetting(McpInstallView.LiveSolveKey, McpInstallView.LiveSolve ? "0" : "1");
            SyncAgentItems();
        }
        private void OnAgentDocs(object sender, RoutedEventArgs e)
        {
            const string url = "https://github.com/Lukas-Wieser/Parametrus/blob/main/docs/AGENT-MCP.md";
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception) { StatusText.Text = url; }
        }

        private void ShowShortcuts() => _ = Dialog("Shortcuts", new ShortcutsView(), "OK");

        private void OnKey(object sender, KeyEventArgs e)
        {
            bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0, shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
            if (e.Source is TextBox) return;
            if (ctrl && e.Key == Key.S) { _ = Save(shift); e.Handled = true; }
            else if (ctrl && e.Key == Key.O) { _ = Open(); e.Handled = true; }
            else if (ctrl && e.Key == Key.N) { _ = New(); e.Handled = true; }
            else if (ctrl && e.Key == Key.Space) { ShowAddNode(_canvas.ScreenCenterWorld); e.Handled = true; }
            else if (e.Key == Key.F5) { _canvas.Recompute(); e.Handled = true; }
            else if (ctrl && e.Key == Key.G && (e.KeyModifiers & KeyModifiers.Shift) != 0) { _ = ComponentEditing.CreateFromSelection(this, _canvas); e.Handled = true; }
            else if (ctrl && e.Key == Key.G) { _canvas.GroupSelection(); e.Handled = true; }
            else if (ctrl && shift && e.Key == Key.I) { _ = ExportGh(); e.Handled = true; }
            else if (ctrl && e.Key == Key.I) { _ = ImportGh(); e.Handled = true; }
        }

        private void SetAutoSolve(bool on)
        {
            _canvas.SetAutoSolve(on);
            AutoSolveItem.IsChecked = on;
        }

        private void SetRunAll(bool on)
        {
            int changed = 0, wired = 0;
            _canvas.Snapshot();
            foreach (var n in _canvas.Graph.Nodes.Where(Hosts.IncludeInRunAll))
            {
                var ip = n.Inputs.FirstOrDefault(i => i.Name == "Run");
                if (ip == null) continue;
                if (ip.Sources.Count > 0) { wired++; continue; }
                ip.PersistentData = DataTree.FromItem(on);
                n.Expire();
                changed++;
            }
            if (changed > 0) { _canvas.IsDirty = true; _canvas.RequestSolve(); }
            StatusText.Text = $"Run {(on ? "on" : "off")} for {changed} {Hosts.Names} node(s)" + (wired > 0 ? $", {wired} with a wired Run input unchanged" : "");
        }

        private bool _checking;

        /// <summary>Click on the connection status (status bar): checks the connection now and reports the result.</summary>
        private void OnMcpTextClick(object sender, PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            e.Handled = true;
            OnConnectAgent(sender, null);
        }

        /// <summary>Status bar: which AI agents (parametrus-mcp processes) are connected right now.</summary>
        internal void UpdateMcpStatus(System.Collections.Generic.IReadOnlyList<Parametrus.Core.Mcp.McpSession> sessions = null)
        {
            sessions = sessions ?? Parametrus.Core.Mcp.McpPresence.List();
            McpText.Inlines.Clear();
            if (sessions.Count == 0)
            {
                McpText.Inlines.Add(new global::Avalonia.Controls.Documents.Run(_mcpProblem == null ? "○ AI agent: not connected" : "⚠ AI agent: not connected (why?)") { Foreground = EditorTheme.TextDim });
                ToolTip.SetTip(McpText, _mcpProblem ?? (_mcpTested
                    ? "The server starts. AI programs read their settings only at start: restart Claude Desktop, Claude Code ... completely."
                    : "No AI agent is connected through MCP.\nClick to connect Claude, Cursor, LM Studio ... (AI agent > Connect AI agent)."));
                return;
            }
            var name = sessions.Count == 1
                ? (string.IsNullOrWhiteSpace(sessions[0].Client) ? "connected" : sessions[0].Client + " connected")
                : sessions.Count + " connected";
            McpText.Inlines.Add(new global::Avalonia.Controls.Documents.Run("● AI agent: " + name) { Foreground = EditorTheme.PortOut });
            ToolTip.SetTip(McpText, string.Join("\n", sessions.Select(s =>
                $"{(string.IsNullOrWhiteSpace(s.Client) ? "MCP client" : s.Client)} ({s.Mode}), folders: {string.Join("; ", s.Roots)}"))
                + (_mcpProblem == null ? "" : "\n\n" + _mcpProblem) + "\n\nClick to open AI agent > Connect AI agent.");
        }

        private void OnHostTextClick(object sender, PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            e.Handled = true;
            UpdateHostStatus(report: true);
        }

        /// <summary>
        /// Connection check off the UI thread (a refused or timing-out connect must not freeze the editor).
        /// <paramref name="report"/>: asked by the user – shows "checking…" and the result in the status line.
        /// </summary>
        private void UpdateHostStatus() => UpdateHostStatus(false);

        private void UpdateHostStatus(bool report)
        {
            var hosts = Hosts.Active.ToList();
            if (hosts.Count == 0)
            {
                _hostSummary = "no host application"; HostText.Text = _hostSummary; HostText.Foreground = EditorTheme.TextDim;
                if (report) StatusText.Text = "No host program – choose one under Solution › Host programs.";
                return;
            }
            var names = Hosts.Names;
            if (report)
            {
                _hostSummary = $"Checking {names}…";
                HostText.Text = _hostSummary;
                HostText.Foreground = EditorTheme.TextDim;
                StatusText.Text = $"Checking the {names} connection…";
            }
            if (_checking) { if (report) _reportPending = true; return; }
            _checking = true;
            // all hosts at the same time: a program that is not running costs a connect timeout
            System.Threading.Tasks.Task.Run(() =>
            {
                var checks = hosts.Select(host => System.Threading.Tasks.Task.Run(() =>
                {
                    bool ok;
                    string detail;
                    try { ok = host.CheckConnection(out detail); }
                    catch (Exception ex) { ok = false; detail = ex.Message; }
                    return (host, ok, detail);
                })).ToArray();
                var results = System.Threading.Tasks.Task.WhenAll(checks).Result;
                Dispatcher.UIThread.Post(() =>
                {
                    _checking = false;
                    // the host words it: "FreeCAD 1.1.0 connected (Bridge 0.8.2)"; the reason of a failure goes to the tooltip
                    string One((IHostAdapter host, bool ok, string detail) r) =>
                        r.ok ? (string.IsNullOrWhiteSpace(r.detail) ? $"{r.host.Name} connected" : r.detail) : $"{r.host.Name} not connected.";
                    var up = results.Count(r => r.ok);
                    // every host in its own colour: a connected one is green even while another is not
                    HostText.Inlines.Clear();
                    for (int i = 0; i < results.Length; i++)
                    {
                        if (i > 0) HostText.Inlines.Add(new global::Avalonia.Controls.Documents.Run("  |  ") { Foreground = EditorTheme.TextDim });
                        var hc = results[i].ok ? EditorTheme.PortOut : EditorTheme.Warning;
                        HostText.Inlines.Add(new global::Avalonia.Controls.Documents.Run(results[i].ok ? "● " : "○ ") { Foreground = hc });
                        HostText.Inlines.Add(new global::Avalonia.Controls.Documents.Run(One(results[i])) { Foreground = hc });
                    }
                    _hostSummary = string.Join("  |  ", results.Select(One));
                    ToolTip.SetTip(HostText, string.Join("\n", results.Where(r => !r.ok).Select(r => r.host.Name + ": " + r.detail)) + (up == results.Length ? "" : "\n\n") + "Click to check the connections.");
                    if (report || _reportPending)
                    {
                        _reportPending = false;
                        StatusText.Text = up == results.Length
                            ? _hostSummary + "."
                            : string.Join("  ", results.Where(r => !r.ok).Select(r => $"{r.host.Name} not connected" + (string.IsNullOrWhiteSpace(r.detail) ? "." : $": {r.detail}")));
                    }
                });
            });
        }

        private bool _reportPending;
        private string _hostSummary = "";

        private void UpdateTitle()
        {
            Title = $"{Hosts.Primary.AppName} – {(_file == null ? "untitled" : Path.GetFileName(_file))}{(_canvas.IsDirty ? " *" : "")}";
            UpdateAgentPass();
        }

        // ------------------------------------------------------------------ inspector

        /// <summary>Adds or removes a host program and restarts Parametrus (node libraries are loaded per host; the last one cannot be removed).</summary>
        private async System.Threading.Tasks.Task ToggleHost(HostOption opt)
        {
            var set = AvaloniaEditor.ActiveHosts.ToList();
            if (!set.Remove(opt)) set.Add(opt);
            if (set.Count == 0) { StatusText.Text = "At least one host program must stay selected."; return; }
            if (_canvas.IsDirty && !await Dialogs.Ask(this, "Parametrus", $"Work with {string.Join(" + ", set.Select(h => h.Title))}? Parametrus restarts; unsaved changes are lost.", "Switch", "Cancel")) return;
            AvaloniaEditor.Restart(string.Join(",", set.Select(h => h.Id)), _canvas.IsDirty ? null : _file);
            _canvas.IsDirty = false;
            Close();
        }

        private void UpdateInspector() => _inspector.Update(_canvas);

        // ------------------------------------------------------------------ dialogs

        private void ShowAddNode(Point world) => Dialogs.AddNode(this, _canvas, world, s => StatusText.Text = s);
        private Task EditText(string title, string text, Action<string> apply) => Dialogs.EditText(this, title, text, apply);
        private Task<int> Info(string title, string text) => Dialogs.Info(this, title, text);
        private Task<bool> Ask(string title, string text, string yes = "Yes", string no = "No") => Dialogs.Ask(this, title, text, yes, no);
        private Task<int> Dialog(string title, Control content, params string[] buttons) => Dialogs.Dialog(this, title, content, buttons);
        // ------------------------------------------------------------------ files

        private static readonly FilePickerFileType ParametrusType = new FilePickerFileType("Parametrus graph") { Patterns = new[] { "*.prmtrs", "*.nodus" } };

        private async Task New()
        {
            if (!await ConfirmDiscard()) return;
            _canvas.NewGraph();
            NoFile();
            UpdateTitle();
        }

        private async Task Open()
        {
            if (!await ConfirmDiscard()) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open", FileTypeFilter = new[] { ParametrusType, FilePickerFileTypes.All } });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path != null) await OpenFile(path);
        }

        public async Task OpenFile(string path, bool askModelWriters = true)
        {
            try
            {
                if (await ShowGraph(GraphSerializer.Load(path), askModelWriters)) { _file = path; _suggestedName = null; UpdateTitle(); }
            }
            catch (Exception ex) { await Info("Open failed", ex.Message); }
        }

        /// <summary>Dark, light or own canvas / node colours (dialog); stored in user-settings.json.</summary>
        private async Task SetColorMode(string mode)
        {
            if (mode != "user") { ColorSettings.Set(mode); RefreshColors(); return; }
            var view = new CustomColorsView(ColorSettings.UserCanvas, ColorSettings.UserNode, ColorSettings.UserRibbon);
            // live: every valid colour shows at once; Cancel goes back to the colours from before
            var old = (ColorSettings.Mode, ColorSettings.UserCanvas, ColorSettings.UserNode, ColorSettings.UserRibbon);
            void Live()
            {
                if (!view.IsValid) return;
                ColorSettings.Preview("user", view.CanvasColor, view.NodeColor, view.RibbonColor);
                RefreshColors();
            }
            view.ColorsChanged += Live;
            Live();
            if (await Dialogs.Dialog(this, "Parametrus – custom colours", view, new[] { "OK", "Cancel" }) != 0)
            {
                ColorSettings.Preview(old.Item1, old.Item2, old.Item3, old.Item4);
                RefreshColors();
                return;
            }
            if (!view.IsValid) { await Info("Parametrus", "Colours not understood – use #RRGGBB."); return; }
            ColorSettings.Set("user", view.CanvasColor, view.NodeColor, view.RibbonColor);
            RefreshColors();
        }

        /// <summary>Node size (%), ribbon text size and ribbon icon size; stored in user-settings.json.</summary>
        private async Task EditUiSizes()
        {
            var view = new UiSizesView();
            // live: changes show at once; Cancel goes back to the sizes from before
            var old = (UiSettings.NodeScale, UiSettings.RibbonFontSize, UiSettings.RibbonIconSize, UiSettings.HeaderFontSize, UiSettings.HeaderIconSize);
            view.SizesChanged += () =>
            {
                UiSettings.Preview(view.NodeScale, view.RibbonFont, view.RibbonIcon, view.HeaderFont, view.HeaderIcon);
                _canvas.InvalidateVisual();
            };
            if (await Dialog("Parametrus – UI sizes", view, "OK", "Cancel") != 0)
            {
                UiSettings.Preview(old.Item1, old.Item2, old.Item3, old.Item4, old.Item5);
                _canvas.InvalidateVisual();
                return;
            }
            UiSettings.Set(view.NodeScale, view.RibbonFont, view.RibbonIcon, view.HeaderFont, view.HeaderIcon);
            _canvas.InvalidateVisual();
        }

        /// <summary>3D preview colours per category and selection; stored in user-settings.json (live, Cancel restores).</summary>
        private async Task EditPreviewColors()
        {
            var view = new PreviewColorsView();
            var old = PreviewColors.Snapshot();
            view.ColorsChanged += () => PreviewColors.Preview(view.Colors);
            var ok = await Dialog("Parametrus – 3D preview colours", view, "OK", "Cancel") == 0;
            if (!ok || !view.IsValid)
            {
                PreviewColors.Preview(old);
                if (ok) await Info("Parametrus", "Colours not understood – use #RRGGBB or leave the box empty.");
                return;
            }
            PreviewColors.Set(view.Colors);
        }

        private void RefreshColors()
        {
            _canvas.InvalidateVisual();
            _preview.InvalidateVisual();
            _preview.Surface.InvalidateVisual();
        }

        private static readonly FilePickerFileType GhType = new FilePickerFileType(".gh definition") { Patterns = new[] { "*.gh" } };

        /// <summary>Converts a .gh definition (see tools/ghimport) and opens the result as a new, unsaved graph.</summary>
        private async Task ImportGh()
        {
            if (!await ConfirmDiscard()) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import .gh file", FileTypeFilter = new[] { GhType, FilePickerFileTypes.All } });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path != null) await ImportGhFile(path);
        }

        /// <summary>Converts <paramref name="path"/> (.gh) and shows it as a new graph; <paramref name="ask"/> = false: no questions (tests).</summary>
        public async Task ImportGhFile(string path, bool ask = true)
        {
            Parametrus.GhImport.ConvertResult r;
            try { r = await Task.Run(() => Parametrus.GhImport.Converter.ConvertFile(path)); }
            catch (Exception ex) { await Info("Import failed", ex.Message); return; }
            try
            {
                if (!await ShowGraph(GraphSerializer.Deserialize(r.Json), askModelWriters: ask, showWarnings: ask)) return;
                NoFile();
                _suggestedName = Path.GetFileNameWithoutExtension(path) + ".prmtrs";
                _canvas.IsDirty = true;
                UpdateTitle();
                var report = Path.ChangeExtension(path, null) + ".import-report.md";
                if (ask && await Ask("Parametrus – import",
                        $"Imported {Path.GetFileName(path)}\n\nObjects read: {r.Objects}\nTop-level nodes: {r.Nodes}, wires: {r.Wires}, groups: {r.Groups}\n" +
                        $"Custom nodes: {r.ClusterDefinitions} definitions, {r.ClusterInstances} instances\nPlaceholders: {r.Placeholders}, problems: {r.Problems}\n\n" +
                        $"Save the import report next to the .gh file?\n({Path.GetFileName(report)})"))
                    File.WriteAllText(report, r.Report, new System.Text.UTF8Encoding(false));
                StatusText.Text = $"Imported {Path.GetFileName(path)} – save it as .prmtrs (Ctrl+S).";
            }
            catch (Exception ex) { await Info("Import failed", ex.Message); }
        }

        /// <summary>Port names of a node type from the registry (used for nodes written as placeholders).</summary>
        private static Parametrus.GhImport.PortNames PortNamesOf(string type)
        {
            try
            {
                var n = NodeRegistry.Create(type);
                return new Parametrus.GhImport.PortNames { Inputs = n.Inputs.Select(i => i.Name).ToArray(), Outputs = n.Outputs.Select(o => o.Name).ToArray(),
                    Defaults = n.Inputs.Select(i => i.IsSetting ? null : Parametrus.Core.Serialization.ValueSerializer.Write(i.DefaultValue)).ToArray() };
            }
            catch (Exception) { return null; }
        }

        /// <summary>Writes the graph as .gh definition (custom components become clusters, see tools/ghimport/GhImport.Lib/Exporter.cs).</summary>
        private async Task ExportGh()
        {
            var name = Path.GetFileNameWithoutExtension(_file ?? _suggestedName ?? "graph") + ".gh";
            var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Export as .gh file", DefaultExtension = "gh", FileTypeChoices = new[] { GhType }, SuggestedFileName = name });
            var path = f?.TryGetLocalPath();
            if (path != null) await ExportGhFile(path);
        }

        /// <summary>Writes the graph to <paramref name="path"/> (.gh); <paramref name="ask"/> = false: no questions (tests).</summary>
        public async Task<Parametrus.GhImport.ExportResult> ExportGhFile(string path, bool ask = true)
        {
            Parametrus.GhImport.ExportResult r;
            try
            {
                var json = GraphSerializer.Serialize(_canvas.Graph);
                r = await Task.Run(() => Parametrus.GhImport.Exporter.ExportFile(json, Path.GetFileName(path), PortNamesOf));
                File.WriteAllBytes(path, r.Data);
            }
            catch (Exception ex) { if (ask) await Info("Export failed", ex.Message); return null; }
            var report = Path.ChangeExtension(path, null) + ".export-report.md";
            if (ask && await Ask("Parametrus – export",
                    $"Exported {Path.GetFileName(path)}\n\nObjects: {r.Objects} (top level), components: {r.Components}, clusters: {r.Clusters}, groups: {r.Groups}\n" +
                    $"Wires: {r.Wires}, dropped: {r.DroppedWires}\nPlaceholders (no counterpart): {r.Placeholders}, notes: {r.Problems.Count}\n\n" +
                    $"Save the export report next to the .gh file?\n({Path.GetFileName(report)})"))
                File.WriteAllText(report, r.Report, new System.Text.UTF8Encoding(false));
            StatusText.Text = $"Exported {Path.GetFileName(path)}.";
            return r;
        }

        /// <summary>Shows a loaded graph (script and model-writer questions, warnings). False when nothing was loaded.</summary>
        private async Task<bool> ShowGraph(LoadResult res, bool askModelWriters, bool showWarnings = true)
        {
            {
                var scripts = FindScripts(res.Graph);
                if (scripts.Count > 0 && askModelWriters &&
                    !await Ask("Parametrus – scripts in file", $"This file contains {scripts.Count} script node(s) ({string.Join(", ", scripts.Select(x => x.Language).Distinct())}).\n\nScripts run with full rights on this computer and can change files and the {Hosts.Names} model. " +
                                                         "Only run them if you trust the source of the file.\n\nRun the scripts?"))
                    foreach (var sn in scripts) sn.Blocked = true;
                int writers = CountModelWriters(res.Graph);
                bool connected = writers > 0 && askModelWriters && await System.Threading.Tasks.Task.Run(() => { try { return Hosts.Active.Any(h => h.CheckConnection(out _)); } catch { return false; } });
                if (writers > 0 && askModelWriters && !connected)
                {
                    // nothing can be written without a connection: solve anyway so the 3D preview shows the geometry
                    SetAutoSolve(true);
                    StatusText.Text = $"{Hosts.Names} is not connected – preview only, nothing was created.";
                }
                else if (writers > 0 && askModelWriters)
                {
                    var run = await Ask($"Parametrus – {Hosts.Names} objects",
                        $"This file creates or changes objects in {Hosts.Names} ({writers} node(s) with Run on).\n\nSolve it now?\n\n" +
                        "No = open with automatic solving switched off; press F5 or switch it on (Solution menu) to create the objects.");
                    SetAutoSolve(run);
                    if (!run) StatusText.Text = $"Automatic solving is off – nothing was created in {Hosts.Names}. F5 = solve now.";
                }
                _canvas.LoadGraph(res.Graph);
                if (!showWarnings) foreach (var w in res.Warnings.Distinct()) Console.Error.WriteLine("warning: " + w);
                else if (res.Warnings.Count > 0) await Info("Loaded with warnings", string.Join("\n", res.Warnings.Distinct().Take(40)) + (res.Warnings.Distinct().Count() > 40 ? "\n…" : ""));
                return true;
            }
        }

        private static List<ScriptNodeBase> FindScripts(NodeGraph g)
        {
            var list = g.Nodes.OfType<ScriptNodeBase>().ToList();
            foreach (var c in g.Nodes.OfType<ComponentNode>()) if (c.InnerGraph != null) list.AddRange(FindScripts(c.InnerGraph));
            return list;
        }

        private static int CountModelWriters(NodeGraph g, int depth = 0)
        {
            int count = 0;
            foreach (var n in g.Nodes)
            {
                if (n is ComponentNode cn && cn.InnerGraph != null && depth < 20) { count += CountModelWriters(cn.InnerGraph, depth + 1); continue; }
                if (!n.Enabled || !Hosts.IsModelWriter(n)) continue;
                var run = n.Inputs.FirstOrDefault(i => i.Name == "Run");
                if (run == null) continue;
                if (run.Sources.Count > 0 || (run.PersistentData != null && run.PersistentData.AllData().Any(v => v is bool b && b))) count++;
            }
            return count;
        }

        private async Task<bool> Save(bool saveAs)
        {
            var path = _file;
            if (path == null || saveAs)
            {
                var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save", DefaultExtension = "prmtrs", FileTypeChoices = new[] { ParametrusType }, SuggestedFileName = _file == null ? (_suggestedName ?? "graph.prmtrs") : Path.GetFileName(_file) });
                path = f?.TryGetLocalPath();
                if (path == null) return false;
            }
            try
            {
                GraphSerializer.Save(_canvas.Graph, path);
                try { GraphHistory.Snapshot(path, "save"); } catch (Exception) { /* the history must never block saving */ }
                var unsaved = _file == null ? _unsavedProject : null;
                _file = path;
                if (unsaved != null) _yolo.Rename(unsaved, ProjectKey);
                _canvas.IsDirty = false;
                UpdateTitle();
                StatusText.Text = "Saved " + path;
                return true;
            }
            catch (Exception ex) { await Info("Save failed", ex.Message); return false; }
        }

        private async Task<bool> ConfirmDiscard()
        {
            if (!_canvas.IsDirty) return true;
            var r = await Dialog("Unsaved changes", new TextBlock { Text = "Save the changes to the current graph?" }, "Save", "Discard", "Cancel");
            if (r == 0) return await Save(false);
            return r == 1;
        }

        private bool _closeConfirmed;

        private async void OnClosing(object sender, WindowClosingEventArgs e)
        {
            if (_closeConfirmed || !_canvas.IsDirty || AvaloniaEditor.ScreenshotFile != null) return;
            e.Cancel = true;
            if (await ConfirmDiscard()) { _closeConfirmed = true; Close(); }
        }

        /// <summary>Renders the window into a PNG (used with --screenshot for checks without a display server UI).</summary>
        public void SaveScreenshot(string file)
        {
            var size = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
            using (var bmp = new RenderTargetBitmap(size, new Vector(96, 96)))
            {
                bmp.Render(this);
                bmp.Save(file);
            }
        }
    }
}
