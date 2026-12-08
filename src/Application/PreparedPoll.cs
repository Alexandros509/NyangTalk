using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NyangTalk.Domain.Conversation;
using NyangTalk.Domain.GameLink;

namespace NyangTalk.Application
{
    public sealed class PollContext
    {
        public StatusSnapshot PreviousStatus;
        public string CurrentLobby;
        public bool Archived, Reload;
        public string[] KnownIds;
    }
    public sealed class PreparedPoll
    {
        public StatusSnapshot Status;
        public bool ReadStatus, Stored = true, Superseded;
        public bool AssetsChanged;
        public string HistoryLobby, HistoryError;
        public List<ChatMessage> History;
        public List<ChatMessage> Messages = new List<ChatMessage>();
        public ParticipantsSnapshot Participants;
        public List<AppearanceRow> Appearance = new List<AppearanceRow>();
        public List<ChestLogRow> ChestLog = new List<ChestLogRow>();
        public List<SendResultRow> Results = new List<SendResultRow>();
        public List<LobbyResult> LobbyResults = new List<LobbyResult>();
        public List<string> Notices = new List<string>();
        public List<RoomSummary> Rooms;
    }
    public sealed partial class ChatService
    {
        private PreparedPoll _prepared;
        private bool _reloadHistoryNext;
        public void InvalidatePreparedView() { _reloadHistoryNext = true; }
        public List<AppearanceRow> Appearance = new List<AppearanceRow>();
        public List<ChestLogRow> PreparedChestLog = new List<ChestLogRow>();
        public List<LobbyResult> PreparedLobbyResults = new List<LobbyResult>();
        public bool UsePreparedRoomCache;
        private List<RoomSummary> _roomCache;
        public void InvalidateRoomsCache() { _roomCache = null; }
        public PollContext CapturePoll()
        {
            return new PollContext { PreviousStatus = Status, CurrentLobby = CurrentLobbyId, Archived = IsArchivedView, Reload = _reloadHistoryNext, KnownIds = _ids.ToArray() };
        }

        /// <summary>Worker-only I/O. Never publishes events or reads mutable controls/preferences.</summary>
        public PreparedPoll PreparePoll(PollContext context)
        {
            var result = new PreparedPoll();
            var read = _exchange.ReadStatus(); result.ReadStatus = read != null; result.Status = read ?? context.PreviousStatus;
            var st = result.Status;
            var lobbyExchange = _exchange as ILobbyExchange;
            if (lobbyExchange != null) result.LobbyResults = lobbyExchange.ReadLobbyResults();
            if (st == null || ExchangeCompatibility.Check(st.Schema, st.ProducerVersion) != ExchangeVerdict.Ok) return result;
            var lobby = st.Lobby == null ? null : st.Lobby.LobbyId;
            if (lobby != null)
            {
                if (!context.Archived && (context.Reload || lobby != context.CurrentLobby))
                {
                    try
                    {
                        result.History = _history.LoadTail(lobby, HistoryWindow.Initial + 1); result.HistoryLobby = lobby;
                        var bounded = _history as IHistoryReadStatus;
                        if (bounded != null && bounded.LastReadLimited) result.Notices.Add("history.viewLimited");
                    }
                    catch (IOException ex) { result.HistoryError = ex.GetType().Name; }
                    catch (UnauthorizedAccessException ex) { result.HistoryError = ex.GetType().Name; }
                }
                var known = new HashSet<string>(context.KnownIds, StringComparer.Ordinal);
                result.Messages = _exchange.ReadNewMessages(lobby).Where(m => m.Id != null && !known.Contains(m.Id)).ToList();
                try
                {
                    if (result.Messages.Count > 0)
                    {
                        var receipts = _history as IReceiptHistory;
                        if (receipts != null) result.Messages = receipts.AppendNew(lobby, st.Lobby.Name, result.Messages);
                        else _history.Append(lobby, st.Lobby.Name, result.Messages);
                    }
                }
                catch (IOException) { result.Stored = false; }
                catch (UnauthorizedAccessException) { result.Stored = false; }
                if (!result.Stored) result.Notices.Add("history.writeFailed");
                else
                {
                    try { _exchange.CommitRead(lobby); }
                    catch (IOException) { result.Notices.Add("history.checkpointFailed"); }
                    catch (UnauthorizedAccessException) { result.Notices.Add("history.checkpointFailed"); }
                }
                result.Participants = _exchange.ReadParticipants();
                result.Results = _exchange.ReadResults();
            }
            result.Appearance = _exchange.ReadAppearance();
            result.ChestLog = _exchange.ReadChestLog();
            try { result.Rooms = _history.ListRooms(); }
            catch (IOException) { result.Notices.Add("history.readFailed"); }
            catch (UnauthorizedAccessException) { result.Notices.Add("history.readFailed"); }
            var after = _exchange.ReadStatus();
            if (after != null && (after.GameSession != st.GameSession || (after.Lobby == null ? null : after.Lobby.LobbyId) != lobby))
            { result.Superseded = true; result.Status = after; }
            return result;
        }

        /// <summary>UI-only state application. A changed game/room never applies the old worker's rows.</summary>
        public void ApplyPrepared(PreparedPoll prepared)
        {
            PreparedChestLog.AddRange(prepared.ChestLog);
            PreparedLobbyResults.AddRange(prepared.LobbyResults);
            if (prepared.Rooms != null) _roomCache = prepared.Rooms;
            if (prepared.Superseded)
            {
                Status = prepared.Status; _reloadHistoryNext = true;
                Link = LinkState.Disconnected;
                _bus.Publish(new LinkStateChanged { State = Link });
                // Results keep their request IDs; they are safe to retain even when the view changed.
                foreach (var r in prepared.Results) Outbox.ApplyResult(r.RequestId, r.Kind, r.Reason);
                if (prepared.Results.Count > 0) _bus.Publish(new OutboxChanged());
                return;
            }
            _prepared = prepared; Appearance = prepared.Appearance;
            try { Poll(); }
            finally { if (!prepared.Stored) _reloadHistoryNext = true; _prepared = null; }
        }
    }
}
