using System;
using System.Collections.Generic;
using System.Reflection;
using NyangTalk.Shared;

namespace NyangTalk.GameLink
{
    /// <summary>Ordinary lobby APIs only. Never uses the UI code-redemption or custom-room creation path.</summary>
    public sealed class LobbyRuntime : IDisposable
    {
        private readonly ContractRuntime _c;
        private readonly Func<object> _current;
        private readonly Action<Dictionary<string, object>> _write;
        private readonly string _game;
        private readonly Dictionary<string, Proof> _resolved = new Dictionary<string, Proof>();
        private Dictionary<string, object> _active;
        private object _candidate;
        private DateTime _deadline;
        private bool _enterReturned;
        private string _phase;
        private sealed class Proof { public object Lobby; public string Source, Target, Code; public DateTime Expires; }
        private sealed class Callback
        {
            public LobbyRuntime Owner; public string Id;
            public void List<T>(T rows, bool failed) { Owner.OnList(Id, rows as Array, failed); }
            public void Enter<T>(T value, bool failed) { Owner.OnEnter(Id, value, failed); }
        }
        public LobbyRuntime(ContractRuntime contract, Func<object> current, string game, Action<Dictionary<string, object>> write)
        { _c = contract; _current = current; _game = game; _write = write; }
        public bool Available { get { bool ok; return _c.Areas.TryGetValue("LobbyControl", out ok) && ok && _c.Has("lobby.isValid") && _c.Has("lobby.steamId"); } }
        public bool Busy { get { return _active != null; } }
        public bool Changing { get { return Busy && (_phase == "joining" || _phase == "leaving" || _phase == "confirming"); } }
        public string Phase { get { return _phase; } }
        public string RequestId { get { return _active == null ? null : Json.Str(_active, "request_id"); } }
        public string CurrentId()
        {
            var lobby = _current(); if (lobby == null) return null;
            var id = _c.Get("steamid.value", _c.Get("lobby.steamId", lobby));
            return id == null || Convert.ToUInt64(id) == 0 ? null : Convert.ToUInt64(id).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        private string Id(object lobby)
        { var value = _c.Get("steamid.value", _c.Get("lobby.steamId", lobby)); return value == null ? null : Convert.ToUInt64(value).ToString(System.Globalization.CultureInfo.InvariantCulture); }
        private bool Matches(string id) { return _active != null && Json.Str(_active, "request_id") == id; }
        private bool SourceMatches() { return _active != null && CurrentId() == Json.Str(_active, "expected_lobby"); }
        private Delegate MakeCallback(string entry, string method, string id)
        {
            var target = _c.Method(entry); var parameters = target.GetParameters();
            var args = parameters[parameters.Length - 1].ParameterType.GetGenericArguments();
            return ContractRuntime.MakeAction(new Callback { Owner = this, Id = id }, method, args[0], args[1]);
        }
        public void Begin(Dictionary<string, object> request, DateTime now)
        {
            if (Busy) { Reply(request, "failed", "busy", null); return; }
            if (!Available) { Reply(request, "failed", "unsupported", null); return; }
            _active = request; _deadline = now.AddSeconds(25); _candidate = null; _enterReturned = false;
            try
            {
                if (!SourceMatches()) { Finish("failed", "room-changed"); return; }
                switch (Json.Str(request, "action"))
                {
                    case "resolve":
                        _phase = "lookup";
                        _c.Call("lobby.filterDistance", null, _c.Get("lobby.worldwide", null));
                        _c.Call("lobby.filterCode", null, "LOBBYCODE", Json.Str(request, "code"), _c.Get("lobby.equal", null));
                        _c.Call("lobby.lookup", null, MakeCallback("lobby.lookup", "List", RequestId)); break;
                    case "join":
                        Proof proof;
                        if (!_resolved.TryGetValue(Json.Str(request, "resolution_id") ?? "", out proof) || proof.Expires < now || proof.Source != CurrentId() || proof.Target != Json.Str(request, "target_id") || proof.Code != Json.Str(request, "code")) { Finish("failed", "expired"); return; }
                        _candidate = proof.Lobby;
                        if (proof.Target == CurrentId()) { Finish("completed", null); return; }
                        if (Blocked(_candidate)) return;
                        // Recheck after all read-only work, immediately before changing the current lobby.
                        if (!SourceMatches()) { Finish("failed", "room-changed"); return; }
                        _phase = "joining";
                        var current = _current();
                        if (current != null && CurrentId() != null) _c.Call("lobby.leave", current);
                        if (CurrentId() != null) { Finish("unknown", "room-changed"); return; }
                        _phase = "joining";
                        _c.Call("lobby.join", _candidate, MakeCallback("lobby.join", "Enter", RequestId)); break;
                    case "leave":
                        _phase = "leaving";
                        var old = _current(); if (old != null && CurrentId() != null) _c.Call("lobby.leave", old); break;
                    default: Finish("failed", "invalid"); break;
                }
            }
            catch (Exception) { Finish(Changing ? "unknown" : "failed", "game-error"); }
        }
        private bool Blocked(object target)
        {
            if (_c.Get("lobby.closed", target) is bool && (bool)_c.Get("lobby.closed", target)) { Finish("failed", "closed"); return true; }
            if (_c.Get("lobby.full", target) is bool && (bool)_c.Get("lobby.full", target)) { Finish("failed", "full"); return true; }
            return false;
        }
        private void OnList(string id, Array rows, bool failed)
        {
            if (!Matches(id)) return;
            try
            {
                if (!SourceMatches()) { Finish("failed", "room-changed"); return; }
                if (failed) { Finish("failed", "connection"); return; }
                if (rows != null && rows.Length > 0) _candidate = rows.GetValue(0);
                else
                {
                    ulong value;
                    try { value = Convert.ToUInt64(_c.Call("lobby.decode", null, Json.Str(_active, "code"))); }
                    catch (Exception) { Finish("failed", "not-found"); return; }
                    if (value == 0) { Finish("failed", "not-found"); return; }
                    _candidate = _c.Call("lobby.fromId", null, value);
                }
                _phase = "lookup-data";
                if (!Convert.ToBoolean(_c.Call("lobby.requestData", null, _candidate))) Finish("failed", "not-found");
            }
            catch (Exception) { Finish("failed", "game-error"); }
        }
        private void OnEnter(string id, object entered, bool failed)
        {
            if (!Matches(id)) return;
            try
            {
                var response = _c.Get("lobby.enterResponse", entered);
                if (failed) { Finish("unknown", "connection"); return; }
                if (Convert.ToInt32(response) != 1)
                {
                    var name = response == null ? "" : response.ToString();
                    Finish("failed", name.EndsWith("Full") ? "full" : name.EndsWith("DoesntExist") ? "not-found" : "entry-denied"); return;
                }
                _enterReturned = true; _phase = "confirming";
            }
            catch (Exception) { Finish("unknown", "game-error"); }
        }
        public void Tick(DateTime now)
        {
            var expired = new List<string>(); foreach (var p in _resolved) if (p.Value.Expires < now) expired.Add(p.Key);
            foreach (var id in expired) _resolved.Remove(id);
            if (!Busy) return;
            try
            {
                if (_phase == "lookup" || _phase == "lookup-data")
                {
                    if (!SourceMatches()) { Finish("failed", "room-changed"); return; }
                    if (_candidate != null && Convert.ToInt32(_c.Get("lobby.memberCount", _candidate) ?? 0) > 0)
                    {
                        if (Blocked(_candidate)) return;
                        if (_resolved.Count >= 32) { Finish("failed", "busy"); return; }
                        _resolved[RequestId] = new Proof { Lobby = _candidate, Source = CurrentId(), Target = Id(_candidate), Code = Json.Str(_active, "code"), Expires = now.AddMinutes(2) };
                        Finish("resolved", null); return;
                    }
                }
                else if (_phase == "leaving" && CurrentId() == null) { Finish("completed", null); return; }
                else if (_enterReturned && CurrentId() == Id(_candidate)) { Finish("completed", null); return; }
                if (now >= _deadline) Finish(Changing ? "unknown" : "failed", "timeout");
            }
            catch (Exception) { Finish(Changing ? "unknown" : "failed", "game-error"); }
        }
        private void Reply(Dictionary<string, object> request, string result, string reason, object target)
        {
            var value = Exchange.Header(Exchange.ComponentVersion);
            value["lobby_command_version"] = (long)LobbyWire.Version; value["request_id"] = Json.Str(request, "request_id");
            value["game_session"] = _game; value["result"] = result; value["reason"] = reason;
            value["target_id"] = target == null ? null : Id(target); value["target_name"] = target == null ? null : _c.Get("lobby.name", target) as string;
            _write(value);
        }
        private void Finish(string result, string reason)
        { var request = _active; var target = _candidate; _active = null; _phase = null; if (request != null) Reply(request, result, reason, target); }
        public void Dispose() { _active = null; _resolved.Clear(); _candidate = null; _phase = null; }
    }
}
