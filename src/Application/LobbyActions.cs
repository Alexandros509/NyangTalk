using System;
using System.Collections.Generic;
using NyangTalk.Domain.GameLink;

namespace NyangTalk.Application
{
    public sealed class LobbyRequest
    { public string Id, Action, GameSession, ExpectedLobby, Code, TargetId, ResolutionId; public DateTime CreatedUtc; }
    public sealed class LobbyResult
    { public string Id, Result, Reason, TargetId, TargetName, GameSession; }
    public interface ILobbyExchange
    { void WriteLobbyRequest(LobbyRequest request); List<LobbyResult> ReadLobbyResults(); }
    public enum LobbyActionPhase { Idle, StartingGame, Resolving, ConfirmJoin, Joining, ConfirmLeave, Leaving, Joined, Left, Failed, Unknown }

    /// <summary>UI-thread use only. Outcomes require both a matching result and observed actual game state.</summary>
    public sealed class LobbyActions
    {
        private readonly ILobbyExchange _exchange; private readonly IClock _clock;
        private string _request, _resolution, _game, _source, _target, _resolvedCode, _lastAction;
        private DateTime _started; private bool _accepted, _sawStatus;
        public LobbyActionPhase Phase { get; private set; }
        public string Code = "";
        public string TargetName { get; private set; }
        public string TargetId { get { return _target; } }
        public string RequestId { get { return _request; } }
        public string Reason { get; private set; }
        public string Detail { get; private set; }
        public bool Busy { get { return Phase == LobbyActionPhase.StartingGame || Phase == LobbyActionPhase.Resolving || Phase == LobbyActionPhase.Joining || Phase == LobbyActionPhase.Leaving; } }
        public bool ChangingRoom { get { return Phase == LobbyActionPhase.Joining || Phase == LobbyActionPhase.Leaving; } }
        public event Action Changed;
        public LobbyActions(ILobbyExchange exchange, IClock clock) { _exchange = exchange; _clock = clock; }
        private void Raise() { var h = Changed; if (h != null) h(); }
        private void Fail(string reason, bool unknown = false) { Reason = reason; Phase = unknown ? LobbyActionPhase.Unknown : LobbyActionPhase.Failed; Raise(); }
        public string Availability(StatusSnapshot status, LinkState link)
        {
            if (status == null) return "connection";
            if (_exchange == null || status.LobbyCommandVersion < 1) return "component-update";
            if (link != LinkState.Connected || _clock.UtcNow - status.WrittenUtc > TimeSpan.FromSeconds(5)) return "connection";
            if (!status.LobbyControlSupported) return "unsupported";
            return status.Ready && !string.IsNullOrEmpty(status.GameSession) && status.CanJoinLobby ? null : "connection";
        }
        public void Resolve(StatusSnapshot status, LinkState link)
        {
            if (Busy) return;
            var code = (Code ?? "").Trim();
            if (code.Length < 5 || code.Length > 12) { Fail("invalid-code"); return; }
            foreach (char c in code) if (char.IsWhiteSpace(c) || char.IsControl(c)) { Fail("invalid-code"); return; }
            var unavailable = Availability(status, link); if (unavailable != null) { Fail(unavailable); return; }
            Code = code; _game = status.GameSession; _source = status.Lobby == null ? null : status.Lobby.LobbyId;
            _resolvedCode = code;
            _target = null; TargetName = null; _resolution = null;
            Submit("resolve", LobbyActionPhase.Resolving);
        }
        private void Submit(string action, LobbyActionPhase phase)
        {
            _request = Guid.NewGuid().ToString("N"); _lastAction = action; _started = _clock.UtcNow; _accepted = false; _sawStatus = false;
            Reason = null; Detail = null; Phase = phase;
            try { _exchange.WriteLobbyRequest(new LobbyRequest { Id = _request, Action = action, GameSession = _game, ExpectedLobby = _source, Code = Code, TargetId = _target, ResolutionId = _resolution, CreatedUtc = _started }); }
            catch (Exception ex) { Detail = ex.GetType().Name; Fail("write-failed", true); return; }
            Raise();
        }
        public void ConfirmJoin(StatusSnapshot status, LinkState link, bool hasSending)
        {
            if (Phase != LobbyActionPhase.ConfirmJoin) return;
            if (Code != _resolvedCode) { Fail("expired"); return; }
            if (hasSending) { Reason = "sending"; Raise(); return; }
            if (!SameSource(status) || Availability(status, link) != null) { Fail("room-changed"); return; }
            if (_target == _source) { Phase = LobbyActionPhase.Joined; Raise(); return; }
            Submit("join", LobbyActionPhase.Joining);
        }
        public void PreviewLeave(StatusSnapshot status)
        {
            if (Busy) return;
            if (status == null || status.Lobby == null) { Phase = LobbyActionPhase.Left; Raise(); return; }
            if (status.LobbyCommandVersion < 1 || !status.CanLeaveLobby) { Fail("component-update"); return; }
            _game = status.GameSession; _source = status.Lobby.LobbyId; TargetName = status.Lobby.Name; Reason = null;
            Phase = LobbyActionPhase.ConfirmLeave; Raise();
        }
        public void ConfirmLeave(StatusSnapshot status, bool hasSending)
        {
            if (Phase != LobbyActionPhase.ConfirmLeave) return;
            if (hasSending) { Reason = "sending"; Raise(); return; }
            if (!SameSource(status)) { Fail("room-changed"); return; }
            if (!status.Ready || !status.CanLeaveLobby || _clock.UtcNow - status.WrittenUtc > TimeSpan.FromSeconds(5)) { Fail("connection"); return; }
            Submit("leave", LobbyActionPhase.Leaving);
        }
        private bool SameSource(StatusSnapshot status)
        { return status != null && status.GameSession == _game && (status.Lobby == null ? null : status.Lobby.LobbyId) == _source; }
        public void StartingGame() { if (Busy) return; _started = _clock.UtcNow; Phase = LobbyActionPhase.StartingGame; Raise(); }
        public void CancelPreview() { if (ChangingRoom || Phase == LobbyActionPhase.Resolving) return; Phase = LobbyActionPhase.Idle; Reason = null; Raise(); }
        public void Observe(StatusSnapshot status, LinkState link, IEnumerable<LobbyResult> results)
        {
            if (Phase == LobbyActionPhase.StartingGame)
            {
                if (status != null && status.WrittenUtc > _started && link == LinkState.Connected && (status.CanJoinLobby || status.LobbyCommandVersion < 1 || !status.LobbyControlSupported))
                { Phase = LobbyActionPhase.Idle; Resolve(status, link); }
                else if (_clock.UtcNow - _started > TimeSpan.FromMinutes(2)) Fail("connection");
                return;
            }
            if (Busy && status != null && status.GameSession != _game) { Fail("game-changed", ChangingRoom); return; }
            foreach (var result in results)
            {
                if (result.Id != _request || result.GameSession != _game || !Busy) continue;
                if (result.Result == "resolved" && Phase == LobbyActionPhase.Resolving)
                {
                    if (!SameSource(status)) { Fail("room-changed"); continue; }
                    _resolution = _request; _target = result.TargetId; TargetName = result.TargetName;
                    if (_target == null) Fail("not-found"); else { Phase = _target == _source ? LobbyActionPhase.Joined : LobbyActionPhase.ConfirmJoin; Raise(); }
                }
                else if (result.Result == "completed") _accepted = true;
                else if (result.Result == "failed") { Detail = result.Reason; Fail(result.Reason ?? "failed"); }
                else { Detail = result.Reason; Fail(result.Reason ?? "unknown", true); }
            }
            if (status != null && status.GameSession == _game && status.WrittenUtc >= _started)
            {
                string actual = status.Lobby == null ? null : status.Lobby.LobbyId;
                _sawStatus = Phase == LobbyActionPhase.Joining ? actual == _target : Phase == LobbyActionPhase.Leaving && actual == null;
                if (_accepted && _sawStatus && (Phase == LobbyActionPhase.Joining || Phase == LobbyActionPhase.Leaving))
                { Phase = Phase == LobbyActionPhase.Joining ? LobbyActionPhase.Joined : LobbyActionPhase.Left; Raise(); }
                else if (Phase == LobbyActionPhase.Unknown && _clock.UtcNow - status.WrittenUtc <= TimeSpan.FromSeconds(5)
                    && ((_lastAction == "join" && actual == _target) || (_lastAction == "leave" && actual == null)))
                { Phase = _lastAction == "join" ? LobbyActionPhase.Joined : LobbyActionPhase.Left; Raise(); }
            }
            if (Busy && _clock.UtcNow - _started > TimeSpan.FromSeconds(35)) Fail("timeout", ChangingRoom);
        }
    }
}
