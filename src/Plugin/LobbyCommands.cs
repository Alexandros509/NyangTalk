using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NyangTalk.Shared;

namespace NyangTalk.GameLink
{
    public sealed partial class GameLinkPlugin
    {
        private LobbyRuntime _lobbyRuntime;
        private readonly RequestLedger _lobbyLedger = new RequestLedger();
        private void WriteLobbyResult(Dictionary<string, object> value)
        {
            var name = Path.Combine(LobbyWire.Results, Json.Str(value, "request_id") + ".json");
            if (!File.Exists(Path.Combine(_dir, name))) WriteAtomic(name, Json.Write(value));
        }
        private void ProcessLobbyCommands()
        {
            if (_lobbyRuntime == null) _lobbyRuntime = new LobbyRuntime(_c, CurrentLobby, _gameSession, WriteLobbyResult);
            _lobbyRuntime.Tick(DateTime.UtcNow);
            var key = SessionKey(); if (key == null) return;
            int handled = 0;
            foreach (var file in Directory.EnumerateFiles(Path.Combine(_dir, LobbyWire.Requests), "*.json"))
            {
                if (handled++ >= 4) break;
                byte[] raw;
                try { if (!ExchangeFiles.TryReadAllBytes(file, out raw, Exchange.MaxRequestBytes)) continue; File.Delete(file); }
                catch (InvalidDataException) { File.Delete(file); continue; }
                catch (IOException) { continue; }
                Dictionary<string, object> request = null; string error;
                try { error = LobbyWire.Verify(raw, key, Path.GetFileNameWithoutExtension(file), _gameSession, _lobbyRuntime.CurrentId(), DateTime.UtcNow, _lobbyLedger, out request); }
                catch (DecoderFallbackException) { continue; }
                if (error != null)
                {
                    if (request != null && error != "duplicate")
                    {
                        var value = Exchange.Header(Version); value["request_id"] = Json.Str(request, "request_id");
                        value["game_session"] = _gameSession; value["result"] = "failed"; value["reason"] = error;
                        WriteLobbyResult(value);
                    }
                    continue;
                }
                if (MyId() == 0)
                {
                    var value = Exchange.Header(Version); value["request_id"] = Json.Str(request, "request_id"); value["game_session"] = _gameSession;
                    value["result"] = "failed"; value["reason"] = "connection";
                    WriteLobbyResult(value); continue;
                }
                _lobbyRuntime.Begin(request, DateTime.UtcNow);
            }
        }
    }
}
