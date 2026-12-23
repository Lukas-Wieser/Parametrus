// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Parametrus.Core.Compat;

namespace Parametrus.Core.Mcp
{
    /// <summary>What a running editor tells about itself (file "%AppData%\Parametrus\editor\&lt;id&gt;.json").</summary>
    public sealed class LiveEditorInfo
    {
        public int Pid { get; set; }
        public string Pipe { get; set; }
        /// <summary>Secret of this editor instance; every request must carry it (the file is readable by the user only).</summary>
        public string Token { get; set; }
        public DateTime StartedUtc { get; set; }
    }

    /// <summary>State of the project open in the editor.</summary>
    public sealed class LiveDocInfo
    {
        /// <summary>The user allows agents to work on the open project (setting in Connect AI agent).</summary>
        public bool Enabled { get; set; }
        /// <summary>Path of the saved file; null for a graph that was never saved.</summary>
        public string File { get; set; }
        public bool Dirty { get; set; }
        public bool Solving { get; set; }
        /// <summary>The user allowed everything for this project without questions (YOLO mode).</summary>
        public bool Yolo { get; set; }
    }

    public sealed class LiveApplyResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        /// <summary>What the editor did besides loading the graph ("solved", "not solved: ...").</summary>
        public string Note { get; set; }
    }

    /// <summary>The editor side of the live service; the editor marshals the calls to its UI thread.</summary>
    public interface ILiveEditorHost
    {
        LiveDocInfo GetInfo();
        /// <summary>The open graph as .prmtrs JSON.</summary>
        string GetText();
        /// <summary>
        /// Replaces the open graph (undoable in the editor). <paramref name="expectHash"/>: <see cref="LiveEditor.Hash"/> of the text the
        /// change is based on - refused when the user changed the graph meanwhile.
        /// </summary>
        LiveApplyResult Apply(string text, string reason, string expectHash);
        /// <summary>
        /// Node sizes as the editor draws them: <c>{"sizes":{"id":[w,h]}}</c>. <c>text</c> in the request: measure that graph
        /// instead of the open one (nothing changes in the editor).
        /// </summary>
        JsonObject Layout(JsonObject request);
        /// <summary>Picture of the open graph (or of <c>text</c>): <c>{"png": base64, "width", "height", "scale", "legend"}</c>.</summary>
        JsonObject Image(JsonObject request);
        /// <summary>
        /// Direct work on the model in the host program (see <see cref="Parametrus.Core.Modeling.ModelActions"/>). May take as long
        /// as the user needs to answer a confirmation. Refusals are thrown.
        /// </summary>
        JsonObject Model(JsonObject request);
    }

    public static class LiveEditor
    {
        public static string DefaultDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), LegacyNames.AppFolder, "editor");

        public static string Hash(string text)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""))).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Running editors (the newest first). Never throws.</summary>
        public static List<LiveEditorInfo> Discover(string dir = null, Func<int, bool> isRunning = null)
        {
            var list = new List<LiveEditorInfo>();
            try
            {
                dir = dir ?? DefaultDir;
                if (!Directory.Exists(dir)) return list;
                isRunning = isRunning ?? IsRunning;
                foreach (var f in Directory.GetFiles(dir, "*.json"))
                {
                    try
                    {
                        var i = JsonSerializer.Deserialize<LiveEditorInfo>(File.ReadAllText(f));
                        if (i == null || string.IsNullOrEmpty(i.Pipe)) continue;
                        if (isRunning(i.Pid)) list.Add(i); else File.Delete(f);   // a crashed editor leaves its file behind
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return list.OrderByDescending(i => i.StartedUtc).ToList();
        }

        private static bool IsRunning(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; }
            catch (Exception) { return false; }
        }

        /// <summary>Sends one request to an editor; the answer is the JSON object of the reply. Throws IOException / TimeoutException when the editor does not answer.</summary>
        public static JsonObject Call(LiveEditorInfo editor, JsonObject request, int timeoutMs = 20000)
        {
            using (var pipe = new NamedPipeClientStream(".", editor.Pipe, PipeDirection.InOut, PipeOptions.None))
            {
                pipe.Connect(Math.Min(timeoutMs, 3000));
                request["token"] = editor.Token;
                var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                w.Write(request.ToJsonString() + "\n");
                string line = null;
                var read = Task.Run(() => line = new StreamReader(pipe, new UTF8Encoding(false)).ReadLine());
                if (!read.Wait(timeoutMs)) throw new TimeoutException("The editor did not answer in time.");
                if (line == null) throw new IOException("The editor closed the connection.");
                return JsonNode.Parse(line) as JsonObject ?? throw new IOException("Unexpected answer from the editor.");
            }
        }
    }

    /// <summary>
    /// The live service of the editor: a named pipe on which an agent (the MCP server) reads and changes the project that is open
    /// in the editor. One JSON line per request and per reply: info, get, set, layout, image, model. The pipe name and a secret token are published in a
    /// file under %AppData% (only the user can read it); requests without the token are refused.
    /// </summary>
    public sealed class LiveEditorServer : IDisposable
    {
        private static int _counter;
        private readonly ILiveEditorHost _host;
        private readonly string _dir;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly string _token;
        private string _presenceFile;

        public string PipeName { get; }

        public LiveEditorServer(ILiveEditorHost host, string dir = null)
        {
            _host = host;
            _dir = dir ?? LiveEditor.DefaultDir;
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            _token = Convert.ToBase64String(bytes);
            PipeName = "parametrus-editor-" + Process.GetCurrentProcess().Id + "-" + Interlocked.Increment(ref _counter);
        }

        public void Start()
        {
            try
            {
                Directory.CreateDirectory(_dir);
                _presenceFile = Path.Combine(_dir, PipeName.Substring("parametrus-editor-".Length) + ".json");
                File.WriteAllText(_presenceFile, JsonSerializer.Serialize(new LiveEditorInfo
                    { Pid = Process.GetCurrentProcess().Id, Pipe = PipeName, Token = _token, StartedUtc = DateTime.UtcNow }));
            }
            catch (Exception) { _presenceFile = null; }
            Task.Run(() => AcceptLoop(_cts.Token));
        }

        private async Task AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var p = pipe;
                    _ = Task.Run(() => Serve(p));
                }
                catch (OperationCanceledException) { pipe?.Dispose(); return; }
                catch (Exception) { pipe?.Dispose(); await Task.Delay(500).ConfigureAwait(false); }
            }
        }

        private void Serve(NamedPipeServerStream pipe)
        {
            using (pipe)
            {
                try
                {
                    var r = new StreamReader(pipe, new UTF8Encoding(false));
                    var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                    var line = r.ReadLine();
                    if (line == null) return;
                    w.Write(Handle(line).ToJsonString() + "\n");
                }
                catch (Exception) { /* a client that disappears is not our problem */ }
            }
        }

        /// <summary>Handles one request (also used directly by tests).</summary>
        public JsonObject Handle(string line)
        {
            try
            {
                var req = JsonNode.Parse(line) as JsonObject;
                if (req == null || (string)req["token"] != _token) return Fail("Not allowed.");
                switch ((string)req["op"])
                {
                    case "info":
                        var i = _host.GetInfo();
                        return new JsonObject { ["ok"] = true, ["enabled"] = i.Enabled, ["file"] = i.File, ["dirty"] = i.Dirty, ["solving"] = i.Solving, ["yolo"] = i.Yolo };
                    case "get":
                        if (!_host.GetInfo().Enabled) return Fail("Live access is switched off in the editor (AI agent > Connect AI agent).");
                        var text = _host.GetText();
                        return new JsonObject { ["ok"] = true, ["text"] = text, ["hash"] = LiveEditor.Hash(text) };
                    case "set":
                        if (!_host.GetInfo().Enabled) return Fail("Live access is switched off in the editor (AI agent > Connect AI agent).");
                        var res = _host.Apply((string)req["text"] ?? "", (string)req["reason"], (string)req["expect_hash"]);
                        return new JsonObject { ["ok"] = res.Ok, ["error"] = res.Error, ["note"] = res.Note };
                    case "model":
                        if (!_host.GetInfo().Enabled) return Fail("Live access is switched off in the editor (Help > Connect AI agent).");
                        var done = _host.Model(req["request"] as JsonObject ?? new JsonObject());
                        return new JsonObject { ["ok"] = true, ["result"] = done };
                    case "layout":
                    case "image":
                        if (!_host.GetInfo().Enabled) return Fail("Live access is switched off in the editor (AI agent > Connect AI agent).");
                        var answer = (string)req["op"] == "layout" ? _host.Layout(req) : _host.Image(req);
                        answer["ok"] = true;
                        return answer;
                    default: return Fail("Unknown operation.");
                }
            }
            catch (Exception ex) { return Fail(ex.Message); }
        }

        private static JsonObject Fail(string error) => new JsonObject { ["ok"] = false, ["error"] = error };

        public void Dispose()
        {
            _cts.Cancel();
            try { if (_presenceFile != null) File.Delete(_presenceFile); } catch (Exception) { }
        }
    }
}
