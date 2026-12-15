using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NyangTalk.Application;
using NyangTalk.Shared;

namespace NyangTalk.Adapters.Storage
{
    /// <summary>Names survive game sessions; existing local PNGs also resolve for history first saved by older apps.</summary>
    public sealed class EmoteCatalog
    {
        public const string Document = "emote-catalog";
        private readonly IDocumentStore _docs;
        private readonly string _folder;
        private readonly object _gate = new object();
        private readonly object _saveGate = new object();
        private int _revision;
        private readonly Dictionary<string, string> _names = new Dictionary<string, string>();
        private readonly Dictionary<string, string> _pictures = new Dictionary<string, string>();
        private bool _dirty;
        private DateTime _retryAt;
        private int _generation;
        public Action<string> Report;
        public int Generation { get { lock (_gate) return _generation; } }
        public string Folder { get { return _folder; } }

        public EmoteCatalog(IDocumentStore docs, string exchangeFolder)
        {
            _docs = docs; _folder = Path.GetFullPath(Path.Combine(exchangeFolder, Exchange.EmoteDir));
            string broken;
            var saved = docs.Load(Document, out broken);
            object value;
            var names = saved != null && saved.TryGetValue("names", out value) ? value as IDictionary<string, object> : null;
            if (names != null) foreach (var item in names)
                if (ValidId(item.Key) && item.Value is string) _names[item.Key] = (string)item.Value;
        }

        private static bool ValidId(string id) { return !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'); }

        public EmoteInfo Find(string id)
        {
            if (!ValidId(id)) return null;
            string name; lock (_gate) _names.TryGetValue(id, out name);
            var file = PictureFile(id);
            return file == null && name == null ? null : new EmoteInfo { File = file, Name = name };
        }

        public bool Remember(IDictionary<string, EmoteInfo> live)
        {
            bool changed = false;
            var pictures = new Dictionary<string, string>();
            if (live != null) foreach (var item in live) if (ValidId(item.Key)) pictures[item.Key] = PictureFile(item.Key);
            lock (_gate)
            {
                if (live != null) foreach (var item in live)
                {
                    if (!ValidId(item.Key) || item.Value == null) continue;
                    string old;
                    if (!string.IsNullOrWhiteSpace(item.Value.Name) && item.Value.Name.Length <= 256 && (!_names.TryGetValue(item.Key, out old) || old != item.Value.Name))
                    { _names[item.Key] = item.Value.Name; _dirty = changed = true; _revision++; }
                    string had, file = pictures[item.Key];
                    if (!_pictures.TryGetValue(item.Key, out had) || had != file) { _pictures[item.Key] = file; changed = true; }
                }
                if (changed) _generation++;
            }
            SavePending(); return changed;
        }

        private string PictureFile(string id)
        {
            var current = Path.Combine(_folder, Exchange.EmotePictureFormat, id + ".png");
            if (File.Exists(current)) return current;
            var old = Path.Combine(_folder, id + ".png");
            return File.Exists(old) ? old : null;
        }

        private void SavePending()
        {
            lock (_saveGate)
            {
                Dictionary<string, object> names; int revision;
                lock (_gate) { if (!_dirty || DateTime.UtcNow < _retryAt) return; revision = _revision; names = _names.ToDictionary(p => p.Key, p => (object)p.Value); }
                bool saved = _docs.Save(Document, new Dictionary<string, object> { { "format", "1.0.0" }, { "names", names } });
                lock (_gate)
                {
                    if (saved) { if (revision == _revision) _dirty = false; return; }
                    _retryAt = DateTime.UtcNow.AddSeconds(30);
                }
                if (Report != null) Report("could not save emote names; retrying later");
            }
        }
    }
}
