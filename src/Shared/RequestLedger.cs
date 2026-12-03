using System;
using System.Collections.Generic;

namespace NyangTalk.Shared
{
    /// <summary>Only the current game generation owns this ledger. Never evict a still-valid ID to make room.</summary>
    public sealed class RequestLedger
    {
        public const int Capacity = 4096;
        private readonly Dictionary<string, DateTime> _processed = new Dictionary<string, DateTime>();
        public bool Seen(string id, DateTime now)
        {
            var old = new List<string>();
            foreach (var kv in _processed) if (kv.Value < now) old.Add(kv.Key);
            foreach (var k in old) _processed.Remove(k);
            return _processed.ContainsKey(id);
        }
        public Exchange.RequestCheck Reserve(string id, DateTime expires, DateTime now)
        {
            if (Seen(id, now)) return Exchange.RequestCheck.Duplicate;
            if (_processed.Count >= Capacity) return Exchange.RequestCheck.Busy;
            _processed.Add(id, expires);
            return Exchange.RequestCheck.Ok;
        }
    }
}
