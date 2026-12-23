// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Parametrus.Bridge
{
    /// <summary>Error reported by the bridge inside the host application (bad profile, unknown object, ...).</summary>
    public sealed class BridgeException : Exception
    {
        public BridgeException(string message) : base(message) { }
    }

    /// <summary>
    /// Connection to a Parametrus bridge addon running inside the host application (FreeCAD, Blender):
    /// one JSON request per line over TCP (127.0.0.1). Thread safe; reconnects automatically after the host was restarted.
    /// </summary>
    public class BridgeClient : IDisposable
    {
        private readonly object _lock = new object();
        private TcpClient _tcp;
        private StreamReader _reader;
        private StreamWriter _writer;
        private int _nextId;

        public BridgeClient(string host, int port, string appName = "host")
        {
            HostName = host;
            Port = port;
            AppName = appName;
        }

        /// <summary>Name used in messages, e.g. "FreeCAD".</summary>
        public string AppName { get; }

        public string HostName { get; }
        public int Port { get; }
        public int ConnectTimeoutMs { get; set; } = 1500;
        public int ReadTimeoutMs { get; set; } = 0;   // 0 = wait as long as the host works (big models can take minutes)
        public bool IsOpen { get { lock (_lock) return _tcp != null && _tcp.Connected; } }

        /// <summary>Port from the environment variable, otherwise <paramref name="fallback"/>.</summary>
        public static int PortFromEnvironment(string variable, int fallback) =>
            int.TryParse(Parametrus.Core.Compat.LegacyNames.Env(variable), out var p) && p > 0 ? p : fallback;

        private void Open()
        {
            Close();
            var tcp = new TcpClient { NoDelay = true };
            var ar = tcp.BeginConnect(HostName, Port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
            {
                tcp.Close();
                throw new IOException($"{AppName} bridge not reachable on {HostName}:{Port} (timeout). Start {AppName} with the Parametrus bridge addon.");
            }
            try { tcp.EndConnect(ar); }
            catch (SocketException ex)
            {
                tcp.Close();
                throw new IOException($"{AppName} bridge not reachable on {HostName}:{Port} ({ex.SocketErrorCode}). Start {AppName} with the Parametrus bridge addon.", ex);
            }
            tcp.ReceiveTimeout = ReadTimeoutMs;
            var st = tcp.GetStream();
            _tcp = tcp;
            _reader = new StreamReader(st, new UTF8Encoding(false));
            _writer = new StreamWriter(st, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
        }

        public void Close()
        {
            try { _tcp?.Close(); } catch { }
            _tcp = null; _reader = null; _writer = null;
        }

        public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
        protected virtual void Dispose(bool disposing) { lock (_lock) Close(); }

        /// <summary>Sends a command and returns its result. Throws <see cref="BridgeException"/> for errors inside the host, IOException when not connected.</summary>
        /// <param name="progress">Progress of the Parametrus solution, shown by the host (optional, bridge 0.8.5).</param>
        public virtual JsonNode Call(string cmd, JsonObject args = null, JsonObject progress = null)
        {
            lock (_lock)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (_tcp == null || !_tcp.Connected) Open();
                        var id = ++_nextId;
                        var req = new JsonObject { ["id"] = id, ["cmd"] = cmd, ["args"] = args ?? new JsonObject() };
                        if (progress != null) req["progress"] = progress;
                        string text;
                        try { text = req.ToJsonString(); }
                        finally { req.Remove("args"); req.Remove("progress"); }   // detach: the caller may send the same args again (retry, "create" after asking)
                        _writer.WriteLine(text);
                        var line = _reader.ReadLine();
                        if (line == null) throw new IOException($"{AppName} closed the connection.");
                        var resp = JsonNode.Parse(line) as JsonObject ?? throw new IOException($"Invalid answer from {AppName}.");
                        if (resp["ok"]?.GetValue<bool>() != true) throw new BridgeException((string)resp["error"] ?? AppName + " error");
                        return resp["result"];
                    }
                    catch (IOException ex) when (IsTimeout(ex))
                    {
                        // the host is still working: never send the command a second time
                        Close();
                        throw new IOException($"{AppName} did not answer in time (still busy?).", ex);
                    }
                    catch (IOException) when (attempt == 0) { Close(); }   // stale connection (FreeCAD restarted): retry once
                    catch (ObjectDisposedException) when (attempt == 0) { Close(); }
                    catch (IOException) { Close(); throw; }
                }
            }
        }

        private static bool IsTimeout(IOException ex) =>
            ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.TimedOut;

        /// <summary>Like <see cref="Call"/> but never throws for connection problems.</summary>
        public bool TryPing(out JsonNode info, out string error)
        {
            try { info = Call("ping"); error = null; return true; }
            catch (Exception ex) { info = null; error = ex.Message; return false; }
        }
    }
}
