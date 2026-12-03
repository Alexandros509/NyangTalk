using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Domain.Conversation;
using NyangTalk.Shared;

namespace NyangTalk.Adapters.Storage
{
    /// <summary>Bounded, rebuildable ID lookup. History remains authoritative; a stale or damaged index is rebuilt.</summary>
    internal sealed class ReceiptIndex
    {
        private readonly string _history, _lobby, _folder, _root;
        private const int BucketLimit = 8 * 1024 * 1024;
        private Dictionary<string, object> _state;
        public ReceiptIndex(string history, string lobby) { _history = history; _lobby = lobby; _root = Path.GetDirectoryName(history); _folder = history + ".receipts"; }
        public static string Hash(byte[] bytes) { using (var h = SHA256.Create()) return BitConverter.ToString(h.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
        private static string IdHash(string id) { return Hash(Encoding.UTF8.GetBytes(id)); }
        public static string Tail(string path, long length)
        {
            if (length == 0) return "";
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            { var b = new byte[(int)Math.Min(64, length)]; f.Position = length - b.Length; if (f.Read(b, 0, b.Length) != b.Length) throw new IOException("history tail changed"); return Convert.ToBase64String(b); }
        }
        private long Length { get { return File.Exists(_history) ? new FileInfo(_history).Length : 0; } }
        private long Stamp { get { return File.Exists(_history) ? File.GetLastWriteTimeUtc(_history).Ticks : 0; } }
        private bool Matches()
        { return _state != null && Json.Long(_state, "length", -1) == Length && Json.Long(_state, "stamp", -1) == Stamp && Json.Str(_state, "tail") == Tail(_history, Length); }
        private Dictionary<string, object> Load()
        {
            PathBoundary.Check(_root, _folder);
            var path = Path.Combine(_folder, "checkpoint.json"); if (!File.Exists(path)) return null;
            object value;
            try { if (!Json.TryParse(Encoding.UTF8.GetString(ExchangeFiles.ReadAllBytes(path)), out value)) return null; }
            catch (InvalidDataException) { return null; }
            var state = Json.Obj(value);
            if (state == null || Json.Long(state, "index_version", 0) != 1 || Json.Obj(state.ContainsKey("buckets") ? state["buckets"] : null) == null) return null;
            return Json.Str(state, "checksum") == Checksum(state) ? state : null;
        }
        private static string Checksum(Dictionary<string, object> state)
        {
            var fields = new Dictionary<string, object> { { "length", Json.Long(state, "length", -1) }, { "stamp", Json.Long(state, "stamp", -1) },
                { "tail", Json.Str(state, "tail") }, { "buckets", new SortedDictionary<string, object>(Json.Obj(state["buckets"]), StringComparer.Ordinal) } };
            return Hash(Encoding.UTF8.GetBytes(Json.Write(fields)));
        }
        private Dictionary<string, object> Hashes { get { return Json.Obj(_state.ContainsKey("buckets") ? _state["buckets"] : null) ?? new Dictionary<string, object>(); } }
        private string ReadBucket(string prefix, Dictionary<string, object> hashes)
        {
            if (!hashes.ContainsKey(prefix)) return "";
            var file = Path.Combine(_folder, prefix + ".ids"); PathBoundary.Check(_root, file);
            var bytes = ExchangeFiles.ReadAllBytes(file, BucketLimit);
            if (Hash(bytes) != hashes[prefix] as string) throw new InvalidDataException("receipt bucket checksum differs");
            return Encoding.ASCII.GetString(bytes);
        }
        public HashSet<string> Existing(IEnumerable<string> ids)
        {
            _state = Load(); if (!Matches()) Rebuild();
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var result = new HashSet<string>(StringComparer.Ordinal); var hashes = Hashes;
                    foreach (var group in ids.Distinct().Select(id => new { Id = id, Hash = IdHash(id) }).GroupBy(p => p.Hash.Substring(0, 2)))
                    {
                        var present = new HashSet<string>(ReadBucket(group.Key, hashes).Split('\n'), StringComparer.Ordinal);
                        foreach (var item in group) if (present.Contains(item.Hash)) result.Add(item.Id);
                    }
                    return result;
                }
                catch (Exception ex)
                {
                    if (attempt > 0 || !(ex is IOException || ex is InvalidDataException)) throw;
                    Rebuild();
                }
            }
        }
        public void Reconcile(long start, string prefix, IList<ChatMessage> appended)
        {
            _state = Load(); if (Matches()) return;
            if (_state == null || Json.Long(_state, "length", -1) != start || Json.Str(_state, "tail") != prefix) { Rebuild(); return; }
            try
            {
                var hashes = Hashes;
                foreach (var group in appended.Select(m => IdHash(m.Id)).Distinct().GroupBy(h => h.Substring(0, 2)))
                {
                    var old = ReadBucket(group.Key, hashes); var seen = new HashSet<string>(old.Split('\n'), StringComparer.Ordinal);
                    var extra = string.Concat(group.Where(seen.Add).Select(h => h + "\n")); var bytes = Encoding.ASCII.GetBytes(old + extra);
                    if (bytes.Length > BucketLimit) throw new IOException("receipt index capacity exceeded");
                    var file = Path.Combine(_folder, group.Key + ".ids"); PathBoundary.Check(_root, file); AtomicFile.WriteAllBytes(file, bytes); hashes[group.Key] = Hash(bytes);
                }
                SaveCheckpoint(_folder, hashes);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is InvalidDataException)) throw;
                // Interrupted bucket publication is never interpreted as an empty receipt set.
                Rebuild();
            }
        }
        private void SaveCheckpoint(string folder, Dictionary<string, object> hashes)
        {
            _state = new Dictionary<string, object> { { "length", Length }, { "stamp", Stamp }, { "tail", Tail(_history, Length) }, { "buckets", hashes } };
            _state["index_version"] = 1L; _state["checksum"] = Checksum(_state);
            AtomicFile.WriteAllText(Path.Combine(folder, "checkpoint.json"), Json.Write(_state));
        }
        private void Rebuild()
        {
            var stage = _folder + ".build-" + Guid.NewGuid().ToString("N"); PathBoundary.Check(_root, stage); Directory.CreateDirectory(stage);
            var writers = new Dictionary<string, StreamWriter>();
            long before = Length, stamp = Stamp; string tail = Tail(_history, before);
            try
            {
                if (File.Exists(_history)) foreach (var line in BoundedLines.Read(_history))
                {
                    var message = FileHistoryStore.FromLine(line, _lobby) as ChatMessage; if (message == null || message.Id == null) continue;
                    var hash = IdHash(message.Id); var prefix = hash.Substring(0, 2); StreamWriter writer;
                    if (!writers.TryGetValue(prefix, out writer)) writers[prefix] = writer = new StreamWriter(Path.Combine(stage, prefix + ".ids"), false, Encoding.ASCII, 4096);
                    writer.Write(hash); writer.Write('\n');
                }
            }
            finally { foreach (var writer in writers.Values) writer.Dispose(); }
            if (before != Length || stamp != Stamp || tail != Tail(_history, Length)) throw new IOException("history changed while rebuilding receipts");
            var hashes = new Dictionary<string, object>();
            foreach (var file in Directory.GetFiles(stage, "*.ids")) { var bytes = ExchangeFiles.ReadAllBytes(file, BucketLimit); hashes[Path.GetFileNameWithoutExtension(file)] = Hash(bytes); }
            SaveCheckpoint(stage, hashes);
            var old = _folder + ".old-" + Guid.NewGuid().ToString("N"); PathBoundary.Check(_root, _folder);
            if (Directory.Exists(_folder)) Directory.Move(_folder, old);
            Directory.Move(stage, _folder);
            if (Directory.Exists(old))
            {
                foreach (var file in Directory.GetFiles(old))
                {
                    PathBoundary.Check(_root, file); var name = Path.GetFileName(file);
                    if (name == "checkpoint.json" || (name.Length == 6 && name.EndsWith(".ids", StringComparison.Ordinal))) File.Delete(file);
                }
                if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
            }
        }
    }
}
