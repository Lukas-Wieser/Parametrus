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
using System.Text.Json;

namespace Parametrus.Core.Modeling
{
    /// <summary>One approval: an agent may do everything in this model without questions while this project is open.</summary>
    public sealed class YoloApproval
    {
        /// <summary>Full path of the project file, or a key of the running editor for a project that was never saved.</summary>
        public string Project { get; set; }
        public string Host { get; set; }
        /// <summary>The model as the host names it: its path, or a name when it was never saved.</summary>
        public string Model { get; set; }
    }

    /// <summary>
    /// The user's YOLO approvals. They are kept in a file of the user, never in the project, so a project from somebody else cannot
    /// bring one along. Approvals for a saved project and a saved model survive a restart; all others end with the editor,
    /// because "Unnamed" is another model next time.
    /// </summary>
    public sealed class YoloApprovals
    {
        private readonly string _file;
        private readonly List<YoloApproval> _list = new List<YoloApproval>();

        public YoloApprovals(string file)
        {
            _file = file;
            try
            {
                if (File.Exists(file))
                    _list.AddRange((JsonSerializer.Deserialize<List<YoloApproval>>(File.ReadAllText(file)) ?? new List<YoloApproval>()).Where(a => a != null && Lasting(a)));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException) { /* unreadable = nothing approved */ }
        }

        public IReadOnlyList<YoloApproval> Of(string project) => _list.Where(a => Same(a.Project, project)).ToList();

        public bool Allows(string project, string host, string model) => _list.Any(a => Same(a.Project, project) && a.Host == host && Same(a.Model, model));

        public void Allow(string project, string host, string model)
        {
            if (string.IsNullOrEmpty(project) || string.IsNullOrEmpty(host) || string.IsNullOrEmpty(model)) throw new ArgumentException("project, host and model are required");
            if (Allows(project, host, model)) return;
            _list.Add(new YoloApproval { Project = project, Host = host, Model = model });
            Save();
        }

        public void Revoke(string project)
        {
            if (_list.RemoveAll(a => Same(a.Project, project)) > 0) Save();
        }

        /// <summary>A project that was never saved got its file: the approvals stay with it.</summary>
        public void Rename(string project, string newProject)
        {
            var moved = Of(project);
            if (moved.Count == 0) return;
            foreach (var a in moved) a.Project = newProject;
            Save();
        }

        /// <summary>True when the approval can be recognised again after a restart: project and model are files.</summary>
        public static bool Lasting(YoloApproval a) => IsPath(a.Project) && IsPath(a.Model);

        private static bool IsPath(string s)
        {
            try { return !string.IsNullOrEmpty(s) && Path.IsPathRooted(s); }
            catch (ArgumentException) { return false; }     // .NET Framework: characters a path cannot have
        }

        private static bool Same(string a, string b) =>
            string.Equals(a, b, Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        /// <summary>Throws when an approval could not be saved, so that revoking never fails silently.</summary>
        private void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file));
            File.WriteAllText(_file, JsonSerializer.Serialize(_list.Where(Lasting).ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
