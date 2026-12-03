using System;
using System.Collections;

namespace NyangTalk.Shared
{
    /// <summary>Identity and membership are both checked: a replaced or cleared bus is rebound exactly once.</summary>
    public sealed class BusSubscription : IDisposable
    {
        private object _owner; private IList _chat, _emote; private Delegate _onChat, _onEmote;
        public long Generation { get; private set; }
        public bool Rebind(object owner, IList chat, IList emote, Delegate onChat, Delegate onEmote)
        {
            if (!object.ReferenceEquals(owner, _owner) || !object.ReferenceEquals(chat, _chat) || !object.ReferenceEquals(emote, _emote))
            { Dispose(); _owner = owner; _chat = chat; _emote = emote; _onChat = onChat; _onEmote = onEmote; Generation++; }
            if (owner == null || chat == null || onChat == null) return false;
            if (!chat.Contains(onChat)) chat.Add(onChat);
            if (emote != null && onEmote != null && !emote.Contains(onEmote)) emote.Add(onEmote);
            return true;
        }
        public void Dispose()
        {
            if (_chat != null && _onChat != null) while (_chat.Contains(_onChat)) _chat.Remove(_onChat);
            if (_emote != null && _onEmote != null) while (_emote.Contains(_onEmote)) _emote.Remove(_onEmote);
            _owner = null; _chat = null; _emote = null; _onChat = null; _onEmote = null;
        }
    }
}
