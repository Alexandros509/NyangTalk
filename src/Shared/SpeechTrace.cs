using System;
using System.Security.Cryptography;
using System.Text;

namespace NyangTalk.Shared
{
    /// <summary>Local diagnostics only. A visible bubble is never converted into a received message or delivery receipt.</summary>
    public sealed class SpeechTrace
    {
        private string _visibleKey;
        private readonly Action<string> _write;
        private readonly byte[] _sessionKey = new byte[32];
        public SpeechTrace(Action<string> write)
        {
            _write = write;
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(_sessionKey);
        }

        public string Key(string text)
        {
            using (var hash = new HMACSHA256(_sessionKey))
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""))).Replace("-", "").Substring(0, 16).ToLowerInvariant();
        }

        public void Bubble(string text, bool visible)
        {
            if (!visible || string.IsNullOrEmpty(text)) { _visibleKey = null; return; }
            var key = Key(text);
            if (key == _visibleKey) return;
            _visibleKey = key;
            _write("native-own-bubble key=" + key + " chars=" + text.Length);
        }

        public void Network(string text) { _write("network-own-chat key=" + Key(text) + " chars=" + (text ?? "").Length); }
    }
}
