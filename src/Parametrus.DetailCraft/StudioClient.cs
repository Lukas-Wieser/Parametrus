// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Parametrus.Bridge;

namespace Parametrus.DetailCraft
{
    /// <summary>
    /// Minimal MCP client for CadCraft Studio's local server. Studio writes {url, token} to "connect.json" while an app
    /// window takes assistants; the file is read again on every call, so a restarted Studio needs no new set-up.
    /// </summary>
    public sealed class StudioClient : IDisposable
    {
        private readonly string _connectFile;
        private readonly HttpClient _http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) };
        private string _session, _url, _token;
        private int _id;

        public StudioClient(string connectFile = null) => _connectFile = connectFile ?? DefaultConnectFile();

        public string ConnectFile => _connectFile;

        /// <summary>Env CADCRAFT_CONNECT_FILE, else where CadCraft Studio writes it on this system.</summary>
        public static string DefaultConnectFile()
        {
            var env = Environment.GetEnvironmentVariable("CADCRAFT_CONNECT_FILE");
            if (!string.IsNullOrEmpty(env)) return env;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CadCraft Studio", "connect.json");
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return Path.Combine(home, "Library", "Application Support", "CadCraft Studio", "connect.json");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, "cadcraft-studio", "connect.json");
        }

        private void ReadConnect()
        {
            string url = null, token = null;
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(_connectFile)) as JsonObject;
                url = (string)j?["url"]; token = (string)j?["token"];
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Text.Json.JsonException) { }
            // only Studio's own server on this computer gets the token
            if (string.IsNullOrEmpty(token) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "http" || !(u.Host == "127.0.0.1" || u.Host == "localhost"))
                throw new IOException($"CadCraft Studio is not reachable (no address in {_connectFile}).");
            if (url != _url || token != _token) _session = null;
            _url = url; _token = token;
        }

        /// <summary>Calls one tool and returns its structured result.</summary>
        public JsonNode CallTool(string name, JsonObject args)
        {
            ReadConnect();
            for (int attempt = 0; ; attempt++)
            {
                if (_session == null) Initialize();
                var status = Post("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args?.DeepClone() ?? new JsonObject() }, out var answer);   // a copy: a retry sends it again
                if (status == HttpStatusCode.NotFound && attempt == 0) { _session = null; continue; }     // session ended: not executed
                var result = Result(status, answer);
                var data = result?["structuredContent"];
                if (result?["isError"]?.GetValue<bool>() == true)
                    throw new BridgeException((string)data?["error"]?["message"] ?? (string)(result["content"] as JsonArray)?.FirstOrDefault()?["text"] ?? name + " failed");
                return data;
            }
        }

        /// <summary>True when Studio offers this tool now (the person's permissions decide which are listed).</summary>
        public bool HasTool(string name)
        {
            ReadConnect();
            for (int attempt = 0; ; attempt++)
            {
                if (_session == null) Initialize();
                var status = Post("tools/list", new JsonObject(), out var answer);
                if (status == HttpStatusCode.NotFound && attempt == 0) { _session = null; continue; }
                return (Result(status, answer)?["tools"] as JsonArray)?.Any(t => (string)t?["name"] == name) == true;
            }
        }

        private void Initialize()
        {
            var status = Post("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "Parametrus", ["version"] = "0.1" },
            }, out var answer);
            Result(status, answer);
            if (_session == null) throw new IOException("CadCraft Studio gave no session.");
        }

        private static JsonNode Result(HttpStatusCode status, JsonNode answer)
        {
            var error = answer?["error"];
            if (error != null) throw new BridgeException((string)error["message"] ?? "CadCraft Studio error");
            if ((int)status >= 300) throw new IOException($"CadCraft Studio answered {(int)status}.");
            return answer?["result"];
        }

        private HttpStatusCode Post(string method, JsonObject parameters, out JsonNode answer)
        {
            var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++_id, ["method"] = method, ["params"] = parameters };
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, _url))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    if (_session != null) req.Headers.Add("Mcp-Session-Id", _session);
                    req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                    using (var res = _http.SendAsync(req).ConfigureAwait(false).GetAwaiter().GetResult())
                    {
                        if (method == "initialize" && res.Headers.TryGetValues("Mcp-Session-Id", out var ids)) _session = ids.FirstOrDefault();
                        var text = res.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
                        if (text.StartsWith("event:") || text.StartsWith("data:"))
                            text = text.Split('\n').Last(l => l.StartsWith("data:")).Substring(5);
                        try { answer = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); }
                        catch (System.Text.Json.JsonException) { answer = null; }
                        return res.StatusCode;
                    }
                }
            }
            catch (HttpRequestException ex) { _session = null; throw new IOException("CadCraft Studio is not reachable: " + ex.Message, ex); }
            catch (OperationCanceledException ex) { throw new IOException("CadCraft Studio did not answer in time.", ex); }
        }

        public void Dispose() => _http.Dispose();
    }
}
