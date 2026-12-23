// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using Parametrus.Blender;
using Parametrus.DetailCraft;
using Parametrus.Core.Hosting;
using Parametrus.Editor.Avalonia;
using Parametrus.FreeCAD;

namespace ParametrusApp
{
    /// <summary>Parametrus: one application for Tekla Structures (Windows), FreeCAD and Blender.</summary>
    public static class Program
    {
        [STAThread]
        public static int Main(string[] args) => AvaloniaEditor.Run(args, Hosts());

        /// <summary>Used by the XAML designer (Visual Studio / Rider previewer) to show the editor windows.</summary>
        public static global::Avalonia.AppBuilder BuildAvaloniaApp() => AvaloniaEditor.BuildApp();

        public static List<HostOption> Hosts()
        {
            var list = new List<HostOption>();
#if NETFRAMEWORK
            list.Add(TeklaHost.Option());
#endif
            list.Add(new HostOption
            {
                Id = "freecad", Title = "FreeCAD", Libraries = new[] { "Parametrus.FreeCAD.dll" },
                Description = "BIM beams, columns and plates, Part solids – via the ParametrusBridge addon (installed and updated by Parametrus).",
                Create = () => { try { BridgeInstaller.EnsureInstalled(); } catch { } return new FreeCadHost(); },
            });
            list.Add(new HostOption
            {
                Id = "blender", Title = "Blender", Libraries = new[] { "Parametrus.Blender.dll" },
                Description = "Steel parts and meshes in Blender – via the Parametrus Bridge addon (installed and updated by Parametrus).",
                Create = () => { try { BlenderInstaller.EnsureInstalled(); } catch { } return new BlenderHost(); },
            });
            list.Add(new HostOption
            {
                Id = "detailcraft", Title = "DetailCraft (preview)", Libraries = new[] { "Parametrus.DetailCraft.dll" },
                Description = "Beams and columns in DetailCraft (CadCraft Studio). In DetailCraft: Settings > Assistants, allow and tick Edit.",
                Create = () => new DetailCraftHost(),
            });
#if !NETFRAMEWORK
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                list.Insert(0, new HostOption
            {
                Id = "tekla", Title = "Tekla Structures", Libraries = new[] { "Parametrus.Tekla.dll" },
                Unavailable = "Only in the Windows build of Parametrus (Tekla's API needs the .NET Framework).",
            });
#endif
            return list;
        }
    }

#if NETFRAMEWORK
    /// <summary>Host adapter for Tekla Structures. Tekla types are only touched after the resolver is installed.</summary>
    public sealed class TeklaHost : HostAdapterBase, Parametrus.Core.Modeling.IModelHost
    {
        public Parametrus.Core.Modeling.IModelAccess Model { get; } = new Parametrus.Tekla.TeklaModelAccess();
        public override string Name => "Tekla";
        public override string NodeIdPrefix => "tekla.";
        protected override IEnumerable<string> RunExcluded => new[] { "tekla.model.delete" };

        public override bool CheckConnection(out string detail)
        {
            var ok = Parametrus.Tekla.TeklaContext.IsConnected;
            if (ok)
            {
                // "2024.0, model X" -> "Tekla 2024.0 connected (model X)"
                var info = Parametrus.Tekla.TeklaContext.ConnectionInfo();
                var parts = info == "connected" ? new string[0] : info.Split(new[] { ", " }, 2, StringSplitOptions.None);
                detail = "Tekla" + (parts.Length > 0 ? " " + parts[0] : "") + " connected" + (parts.Length > 1 ? $" ({parts[1]})" : "");
                return true;
            }
            detail = Parametrus.Tekla.TeklaContext.LastError;
            // Tekla runs, but the loaded API belongs to another version: say so (a restart of Parametrus fixes it)
            foreach (var r in TeklaAssemblyResolver.Running())
            {
                var mismatch = Parametrus.Tekla.TeklaContext.VersionMismatch(r.Version);
                if (mismatch != null) { detail = mismatch; break; }
            }
            return false;
        }

        public override string Diagnostics()
        {
            string api;
            try { api = Parametrus.Tekla.TeklaContext.ApiInfo(); } catch (Exception ex) { api = "not loaded: " + ex.Message; }
            string state;
            try { state = CheckConnection(out var d) ? "connected – " + d : "not connected – " + d; } catch (Exception ex) { state = ex.Message; }
            return $"Connection: {state}\nTekla Open API: {api}\n" + TeklaAssemblyResolver.Diagnostics();
        }

        private static bool _installed;

        public static HostOption Option()
        {
            if (!_installed) { TeklaAssemblyResolver.Install(AppDomain.CurrentDomain.BaseDirectory); _installed = true; }
            return new HostOption
            {
                Id = "tekla", Title = "Tekla Structures", Libraries = new[] { "Parametrus.Tekla.dll" },
                Description = "Parts, bolts, welds, components and drawings in the open Tekla model.",
                Unavailable = TeklaAssemblyResolver.SearchDirectories.Count == 0 ? "Tekla Structures not found (set PARAMETRUS_TEKLA_BIN)." : null,
                Create = () => new TeklaHost(),
            };
        }
    }
#endif
}
