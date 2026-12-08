using System;
using System.Collections.Generic;
using System.Linq;

namespace NyangTalk.Domain.Conversation
{
    /// <summary>Compact only already-grouped meows for display; preserve counts, people, time span and raw records.</summary>
    public sealed class MeowAccumulator
    {
        public const int MaxEntries = 10000;
        public const int MaxCharacters = 4 * 1024 * 1024;
        public readonly List<ChatMessage> Messages = new List<ChatMessage>();
        private readonly Dictionary<string, ChatMessage> _open = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
        private readonly bool _reverse;
        private DateTime _edge;
        private long _characters;
        public bool Limited { get; private set; }
        public MeowAccumulator(bool reverse = false) { _reverse = reverse; }
        private bool Reserve(ChatMessage message)
        {
            long size = (message.Body ?? "").Length + (message.Id ?? "").Length + (message.SenderId ?? "").Length
                + (message.SenderName ?? "").Length + (message.GameSession ?? "").Length + 128;
            if (Messages.Count >= MaxEntries || size > MaxCharacters - _characters) { Limited = true; return false; }
            _characters += size; return true;
        }
        public bool Add(ChatMessage message)
        {
            if (!MeowCatalog.IsMeow(message))
            { _open.Clear(); if (!Reserve(message)) return false; Messages.Add(message); return true; }
            var gap = TimeSpan.FromSeconds(TimelineOptions.MeowGapSeconds);
            if (_open.Count == 0 || (_reverse ? _edge - message.LastTimestampUtc : message.TimestampUtc - _edge) > gap)
            { _open.Clear(); _edge = _reverse ? message.TimestampUtc : message.LastTimestampUtc; }
            else _edge = _reverse ? (_edge < message.TimestampUtc ? _edge : message.TimestampUtc)
                : (_edge > message.LastTimestampUtc ? _edge : message.LastTimestampUtc);
            string key = (message.SenderId ?? "") + "\u0001" + message.Body + "\u0001" + (message.GameSession ?? "") + "\u0001" + message.IsMine;
            ChatMessage existing;
            if (_open.TryGetValue(key, out existing))
            {
                existing.Occurrences = (int)Math.Min(int.MaxValue, (long)existing.Occurrences + Math.Max(1, message.Occurrences));
                var last = existing.LastTimestampUtc > message.LastTimestampUtc ? existing.LastTimestampUtc : message.LastTimestampUtc;
                if (message.TimestampUtc < existing.TimestampUtc || (_reverse && message.TimestampUtc == existing.TimestampUtc))
                { existing.TimestampUtc = message.TimestampUtc; existing.Id = message.Id; existing.SenderName = message.SenderName; }
                existing.LastOccurrenceUtc = last;
                return true;
            }
            if (!Reserve(message)) return false;
            var copy = new ChatMessage { Id = message.Id, LobbyId = message.LobbyId, SenderId = message.SenderId,
                SenderName = message.SenderName, Body = message.Body, Kind = message.Kind, EmoteId = message.EmoteId,
                TimestampUtc = message.TimestampUtc, IsMine = message.IsMine, GameSession = message.GameSession,
                EventSequence = message.EventSequence, Occurrences = Math.Max(1, message.Occurrences), LastOccurrenceUtc = message.LastOccurrenceUtc };
            _open[key] = copy; Messages.Add(copy); return true;
        }
        public List<ChatMessage> Ordered()
        {
            // Backward disk reads must restore file order when several events share a millisecond.
            IEnumerable<ChatMessage> source = _reverse ? Messages.AsEnumerable().Reverse() : Messages;
            return source.OrderBy(m => m.TimestampUtc).ToList();
        }
    }
}
