using System;
using System.Collections.Generic;

namespace NyangTalk.Application
{
    /// <summary>Drafts belong to a lobby. Legacy text without an owner is never assigned by guessing.</summary>
    public sealed class DraftBook
    {
        private readonly IDocumentStore _docs;
        private readonly Dictionary<string, string> _rooms = new Dictionary<string, string>(StringComparer.Ordinal);
        public string Legacy { get; private set; }
        public bool ReadFailed { get; private set; }
        public DraftBook(IDocumentStore docs)
        {
            _docs = docs; string broken;
            var d = docs.Load("room-drafts", out broken);
            if (broken != null || (d == null && (docs.Exists("room-drafts") || docs.HasBrokenCopy("room-drafts")))) ReadFailed = true;
            if (d != null)
            {
                var rooms = d.ContainsKey("rooms") ? d["rooms"] as IDictionary<string, object> : null;
                if (rooms != null) foreach (var kv in rooms) if (kv.Value is string) _rooms[kv.Key] = (string)kv.Value;
                Legacy = Text(d, "legacy"); return;
            }
            if (ReadFailed) return;
            var old = docs.Load("draft", out broken);
            Legacy = Text(old, "text");
        }
        private static string Text(IDictionary<string, object> value, string key)
        { object text; return value != null && value.TryGetValue(key, out text) ? text as string : null; }
        private static string Key(string lobby) { return lobby == null ? "unassigned" : "room:" + lobby; }
        public string Get(string lobby) { string text; return _rooms.TryGetValue(Key(lobby), out text) ? text : ""; }
        public void Set(string lobby, string text) { _rooms[Key(lobby)] = text ?? ""; }
        public void ClearLegacy() { Legacy = null; }
        public bool Save()
        {
            if (ReadFailed) return false;
            var rooms = new Dictionary<string, object>(); foreach (var kv in _rooms) rooms[kv.Key] = kv.Value;
            return _docs.Save("room-drafts", new Dictionary<string, object> { { "format", 1L }, { "rooms", rooms }, { "legacy", Legacy } });
        }
    }
}
