using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NyangTalk.Shared;

namespace NyangTalk.App.Demo
{
    public sealed partial class FakeGame
    {
        public sealed class LobbyFixture { public string Id, Name, Code; public bool Full, Closed; }
        public int LobbyProtocol = 1;
        public bool LobbySupported = true, DeferLobbyResults;
        public string JoinFailure;
        public readonly List<string> LobbyMutations = new List<string>();
        public readonly Dictionary<string, LobbyFixture> Lobbies = new Dictionary<string, LobbyFixture>(StringComparer.Ordinal)
        { { "ROOMB", new LobbyFixture { Id = "109775240000999999", Name = "다른 데모 로비", Code = "ROOMB" } } };
        private readonly Dictionary<string, Tuple<LobbyFixture, DateTime, string>> _lobbyProofs = new Dictionary<string, Tuple<LobbyFixture, DateTime, string>>();
        private readonly RequestLedger _lobbyRequests = new RequestLedger();
        private readonly List<Dictionary<string, object>> _delayedLobbyResults = new List<Dictionary<string, object>>();
        public void FlushLobbyResults()
        {
            foreach (var result in _delayedLobbyResults) Write(Path.Combine(LobbyWire.Results, Json.Str(result, "request_id") + ".json"), Json.Write(result));
            _delayedLobbyResults.Clear();
        }
        private void ProcessLobbyCommands(DateTime now)
        {
            var folder = Path.Combine(_dir, LobbyWire.Requests); if (!Directory.Exists(folder)) return;
            var key = Convert.FromBase64String(File.ReadAllText(Path.Combine(_dir, Exchange.SessionKeyFile)).Trim());
            foreach (var file in Directory.GetFiles(folder, "*.json"))
            {
                var raw = File.ReadAllBytes(file); File.Delete(file); Dictionary<string, object> request;
                var error = LobbyWire.Verify(raw, key, Path.GetFileNameWithoutExtension(file), GameSession, LobbyId, now, _lobbyRequests, out request);
                if (request == null || error == "duplicate") continue;
                var result = Exchange.Header(Producer); result["request_id"] = Json.Str(request, "request_id"); result["game_session"] = GameSession;
                result["result"] = "failed"; result["reason"] = error;
                if (error == null && (LobbyProtocol < 1 || !LobbySupported)) error = "unsupported";
                if (error == null)
                {
                    switch (Json.Str(request, "action"))
                    {
                        case "resolve":
                            LobbyFixture target;
                            if (Json.Str(request, "code") == LobbyCode && LobbyId != null) target = new LobbyFixture { Id = LobbyId, Name = LobbyName, Code = LobbyCode };
                            else Lobbies.TryGetValue(Json.Str(request, "code"), out target);
                            if (target == null) error = "not-found";
                            else if (target.Full || target.Closed) error = target.Full ? "full" : "closed";
                            else
                            {
                                _lobbyProofs[Json.Str(request, "request_id")] = Tuple.Create(target, now.AddMinutes(2), LobbyId);
                                result["result"] = "resolved"; result["target_id"] = target.Id; result["target_name"] = target.Name;
                            }
                            break;
                        case "join":
                            Tuple<LobbyFixture, DateTime, string> proof;
                            if (!_lobbyProofs.TryGetValue(Json.Str(request, "resolution_id") ?? "", out proof) || proof.Item2 < now || proof.Item3 != LobbyId || proof.Item1.Id != Json.Str(request, "target_id") || proof.Item1.Code != Json.Str(request, "code")) error = "expired";
                            else
                            {
                                if (LobbyId != null && LobbyId != proof.Item1.Id) { LobbyMutations.Add("leave:" + LobbyId); LobbyId = null; }
                                LobbyMutations.Add("join:" + proof.Item1.Id);
                                if (JoinFailure != null) error = JoinFailure;
                                else { LobbyId = proof.Item1.Id; LobbyName = proof.Item1.Name; LobbyCode = proof.Item1.Code; result["result"] = "completed"; }
                            }
                            break;
                        case "leave":
                            if (LobbyId != null) LobbyMutations.Add("leave:" + LobbyId);
                            LobbyId = null; result["result"] = "completed"; break;
                    }
                }
                result["reason"] = error;
                if (DeferLobbyResults) _delayedLobbyResults.Add(result);
                else Write(Path.Combine(LobbyWire.Results, Json.Str(request, "request_id") + ".json"), Json.Write(result));
            }
        }
    }
}
