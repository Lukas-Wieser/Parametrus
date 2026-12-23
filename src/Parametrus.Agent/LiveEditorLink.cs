// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Linq;
using System.Text.Json.Nodes;
using Parametrus.Core.Mcp;

namespace Parametrus.Agent
{
    /// <summary>State of the project open in a running editor, as the tools see it.</summary>
    public sealed class LiveState
    {
        public bool Enabled { get; set; }
        public string File { get; set; }
        public bool Dirty { get; set; }
        public bool Solving { get; set; }
        /// <summary>The user allowed everything for this project (YOLO mode).</summary>
        public bool Yolo { get; set; }
    }

    /// <summary>Connection from the tools to the project that is open in the running editor.</summary>
    public interface ILiveEditor
    {
        /// <summary>Null when no editor runs.</summary>
        LiveState Info();
        /// <summary>The open graph as JSON text.</summary>
        string Get();
        /// <summary>Replaces the open graph. Returns the editor's note; throws <see cref="ToolException"/> when the editor refuses.</summary>
        string Set(string text, string reason, string expectHash);
        /// <summary>Node sizes of the open graph or of <paramref name="text"/> ("sizes": id -> [w, h]). Null when no editor can measure.</summary>
        JsonObject Layout(string text);
        /// <summary>Picture of the open graph or of request["text"]. Throws <see cref="ToolException"/> when no editor can draw it.</summary>
        JsonObject Image(JsonObject request);
        /// <summary>Direct model request (read, select, change). Throws <see cref="ToolException"/> when the editor refuses.</summary>
        JsonObject Model(JsonObject request);
    }

    /// <summary>Finds the newest running editor (named pipe, see <see cref="LiveEditorServer"/>) on every call, so the editor may start or stop at any time.</summary>
    public sealed class LiveEditorLink : ILiveEditor
    {
        private readonly string _dir;
        public LiveEditorLink(string dir = null) { _dir = dir; }

        /// <summary>A change may wait for the user's answer in the editor (the dialog gives up after 120 s).</summary>
        private const int ModelTimeoutMs = 180000;

        private JsonObject Call(JsonObject req, bool required, int timeoutMs = 20000)
        {
            foreach (var e in LiveEditor.Discover(_dir))
            {
                try { return LiveEditor.Call(e, req, timeoutMs); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is TimeoutException || ex is UnauthorizedAccessException || ex is System.Text.Json.JsonException) { }
            }
            if (required) throw new ToolException("No Parametrus editor answers. Start the editor, or give a .prmtrs file.");
            return null;
        }

        public LiveState Info()
        {
            var r = Call(new JsonObject { ["op"] = "info" }, false);
            if (r == null || r["ok"]?.GetValue<bool>() != true) return null;
            return new LiveState { Enabled = r["enabled"]?.GetValue<bool>() == true, File = (string)r["file"], Dirty = r["dirty"]?.GetValue<bool>() == true, Solving = r["solving"]?.GetValue<bool>() == true, Yolo = r["yolo"]?.GetValue<bool>() == true };
        }

        public string Get()
        {
            var r = Call(new JsonObject { ["op"] = "get" }, true);
            if (r["ok"]?.GetValue<bool>() != true) throw new ToolException((string)r["error"] ?? "The editor refused.");
            return (string)r["text"];
        }

        public JsonObject Layout(string text)
        {
            var r = Call(new JsonObject { ["op"] = "layout", ["text"] = text }, false);
            return r != null && r["ok"]?.GetValue<bool>() == true ? r : null;   // null: no editor, or an older one
        }

        public JsonObject Model(JsonObject request)
        {
            var req = new JsonObject { ["op"] = "model", ["request"] = request.DeepClone() };
            JsonObject r = null;
            foreach (var e in LiveEditor.Discover(_dir))
            {
                // a change is never sent twice: after a timeout or a broken pipe the editor may still write it
                try { r = LiveEditor.Call(e, req, ModelTimeoutMs); break; }
                catch (UnauthorizedAccessException) { }
                catch (TimeoutException ex) { throw new ToolException("No answer from the editor (" + ex.Message + "). Check the model before repeating a change."); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is System.Text.Json.JsonException)
                {
                    throw new ToolException("The connection to the editor broke (" + ex.Message + "). Check the model before repeating a change.");
                }
            }
            if (r == null) throw new ToolException("No Parametrus editor answers. Direct model tools need the running editor.");
            if (r["ok"]?.GetValue<bool>() != true)
                throw new ToolException((string)r["error"] == "Unknown operation." ? "The running Parametrus editor is too old for direct model actions; update it." : (string)r["error"] ?? "The editor refused.");
            var result = (JsonObject)r["result"];
            r.Remove("result");
            return result;
        }

        public JsonObject Image(JsonObject request)
        {
            var req = (JsonObject)request.DeepClone();
            req["op"] = "image";
            var r = Call(req, true);
            if (r["ok"]?.GetValue<bool>() != true)
                throw new ToolException((string)r["error"] == "Unknown operation." ? "The running Parametrus editor is too old to draw pictures; update it." : (string)r["error"] ?? "The editor refused.");
            r.Remove("ok");
            return r;
        }

        public string Set(string text, string reason, string expectHash)
        {
            var r = Call(new JsonObject { ["op"] = "set", ["text"] = text, ["reason"] = reason, ["expect_hash"] = expectHash }, true);
            if (r["ok"]?.GetValue<bool>() != true) throw new ToolException((string)r["error"] ?? "The editor refused.");
            return (string)r["note"];
        }
    }
}
