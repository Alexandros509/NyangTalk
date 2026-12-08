using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using NyangTalk.Application;
using NyangTalk.Domain.Conversation;
using NyangTalk.Shared;

namespace NyangTalk.Adapters.Storage
{
    public static class AppPaths
    {
        public static string Root()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NyangTalk");
        }
    }

    /// <summary>JSON documents under the app data folder; damaged files are kept as .broken-&lt;date&gt; (90-SPEC 2장).</summary>
    public sealed class JsonDocumentStore : IDocumentStore
    {
        private readonly string _dir;
        public JsonDocumentStore(string dir) { _dir = dir; Directory.CreateDirectory(dir); }

        private string PathOf(string name) { return Path.Combine(_dir, name + ".json"); }

        public bool Exists(string name) { return File.Exists(PathOf(name)); }

        public bool HasBrokenCopy(string name) { return Directory.GetFiles(_dir, name + ".json.broken-*").Length > 0; }

        public IDictionary<string, object> Load(string name, out string brokenCopy)
        {
            brokenCopy = null;
            var path = PathOf(name);
            string text;
            try { text = AtomicFile.ReadAllText(path); }
            catch (IOException) { return null; }
            if (text == null) return null;
            object o;
            if (Json.TryParse(text, out o) && o is Dictionary<string, object>) return (Dictionary<string, object>)o;
            var copy = path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            try { File.Move(path, copy); brokenCopy = copy; } catch (IOException) { brokenCopy = path; }
            return null;
        }

        public bool Save(string name, IDictionary<string, object> doc)
        {
            try { AtomicFile.WriteAllText(PathOf(name), Json.Write(doc)); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Conversation records: one NDJSON file per room plus a small index (90-SPEC 2·3장).</summary>
    public sealed class FileHistoryStore : IHistoryStore, IReceiptHistory, IHistoryReadStatus
    {
        private readonly string _dir;
        private readonly object _lock = new object();
        public const int FormatVersion = 1;

        public string RecoveryError { get; private set; }
        public FileHistoryStore(string dir)
        {
            _dir = dir; Directory.CreateDirectory(dir);
            foreach (var journal in Directory.EnumerateFiles(dir, "*.ndjson.pending.json").Take(128))
            {
                try
                {
                    object value;
                    if (!Json.TryParse(Encoding.UTF8.GetString(ExchangeFiles.ReadAllBytes(journal, MaxPendingBytes)), out value)) throw new IOException("history recovery journal unreadable");
                    var lobby = Json.Str(Json.Obj(value), "lobby");
                    if (lobby == null || !string.Equals(Path.GetFullPath(Pending(lobby)), Path.GetFullPath(journal), StringComparison.OrdinalIgnoreCase)) throw new IOException("history recovery path differs");
                    RecoverAppend(lobby);
                }
                catch (IOException ex) { RecoveryError = ex.Message; }
                catch (UnauthorizedAccessException ex) { RecoveryError = ex.Message; }
            }
        }

        private string FileOf(string lobbyId) { return Path.Combine(_dir, Exchange.SafeId(lobbyId) + ".ndjson"); }
        private string IndexPath { get { return Path.Combine(_dir, "index.json"); } }

        public static string ToLine(ChatMessage m)
        {
            if (m.Occurrences != 1) throw new InvalidDataException("Display rollups must not replace raw history records");
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            d["v"] = (long)FormatVersion; d["t"] = "msg"; d["id"] = m.Id; d["sender_id"] = m.SenderId; d["sender_name"] = m.SenderName;
            d["body"] = m.Body; d["kind"] = m.Kind == MessageKind.Emote ? "emote" : (m.Kind == MessageKind.Other ? "other" : "text");
            d["emote_id"] = m.EmoteId; d["time_utc"] = Exchange.Iso(m.TimestampUtc); d["mine"] = m.IsMine;
            d["game_session"] = m.GameSession; d["event_sequence"] = m.EventSequence;
            d["lobby_id"] = m.LobbyId; d["record_sha256"] = Exchange.MessageChecksum(d);
            return Json.Write(d);
        }

        public static object FromLine(string line, string lobbyId)
        {
            object o;
            if (!Json.TryParse(line, out o)) return null;
            var d = Json.Obj(o);
            if (d == null) return null;
            var checksum = Json.Str(d, "record_sha256");
            if (checksum != null && checksum != Exchange.MessageChecksum(d)) return null;
            DateTime t;
            if (!Exchange.TryIso(Json.Str(d, "time_utc"), out t)) return null;
            var type = Json.Str(d, "t");
            if (type != "msg") return null;
            var kind = Json.Str(d, "kind");
            return new ChatMessage
            {
                Id = Json.Str(d, "id"), LobbyId = lobbyId, SenderId = Json.Str(d, "sender_id"), SenderName = Json.Str(d, "sender_name"),
                Body = Json.Str(d, "body") ?? "", Kind = kind == "emote" ? MessageKind.Emote : (kind == "other" ? MessageKind.Other : MessageKind.Text),
                EmoteId = Json.Str(d, "emote_id"), TimestampUtc = t, IsMine = Json.Bool(d, "mine", false),
                GameSession = Json.Str(d, "game_session"), EventSequence = Json.Long(d, "event_sequence", 0)
            };
        }

        public void Append(string lobbyId, string lobbyName, IList<ChatMessage> messages)
        {
            AppendNew(lobbyId, lobbyName, messages);
        }

        public List<ChatMessage> AppendNew(string lobbyId, string lobbyName, IList<ChatMessage> messages)
        {
            lock (_lock)
            {
                RecoverAppend(lobbyId);
                var wanted = new HashSet<string>(messages.Where(m => m.Id != null).Select(m => m.Id), StringComparer.Ordinal);
                var path = FileOf(lobbyId);
                var receipts = new ReceiptIndex(path, lobbyId);
                wanted.ExceptWith(receipts.Existing(wanted));
                var fresh = new List<ChatMessage>();
                foreach (var m in messages) if (m.Id != null && wanted.Remove(m.Id)) fresh.Add(m);
                if (fresh.Count == 0) return fresh;
                var idx = LoadIndex();
                var entry = Json.Obj(idx.ContainsKey(lobbyId) ? idx[lobbyId] : null);
                long start = File.Exists(path) ? new FileInfo(path).Length : 0;
                var data = string.Join("\n", fresh.Select(ToLine)) + "\n";
                if (fresh.Any(m => Encoding.UTF8.GetByteCount(ToLine(m)) > 128 * 1024)) throw new IOException("history record too large");
                if (Encoding.UTF8.GetByteCount(data) > MaxPendingBytes / 2) throw new IOException("history batch too large");
                DateTime priorLast; Exchange.TryIso(Json.Str(entry, "last_utc"), out priorLast); var last = fresh.Max(m => m.TimestampUtc); if (last < priorLast) last = priorLast;
                var pending = new Dictionary<string, object> {
                    { "lobby", lobbyId }, { "name", lobbyName }, { "start", start }, { "prefix", Prefix(path, start) }, { "data", data },
                    { "data_sha256", ReceiptIndex.Hash(Encoding.UTF8.GetBytes(data)) },
                    { "count", Json.Long(entry, "count", 0) + fresh.Count }, { "last", Exchange.Iso(last) }
                };
                AtomicFile.WriteAllText(Pending(lobbyId), Json.Write(pending));
                if (AppendCheckpoint != null) AppendCheckpoint("prepared");
                RecoverAppend(lobbyId);
                return fresh;
            }
        }

        private const int MaxPendingBytes = 16 * 1024 * 1024;
        public static Action<string> AppendCheckpoint;
        private string Pending(string id) { return FileOf(id) + ".pending.json"; }
        private static string Prefix(string file, long length)
        {
            if (length == 0) return "";
            using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            { var b = new byte[(int)Math.Min(64, length)]; f.Position = length - b.Length; if (f.Read(b, 0, b.Length) != b.Length) throw new IOException("history prefix changed"); return Convert.ToBase64String(b); }
        }

        private void RecoverAppend(string lobbyId)
        {
            var journal = Pending(lobbyId);
            if (!File.Exists(journal)) return;
            object value;
            if (!Json.TryParse(Encoding.UTF8.GetString(ExchangeFiles.ReadAllBytes(journal, MaxPendingBytes)), out value)) throw new IOException("history recovery journal unreadable");
            var d = Json.Obj(value);
            if (d == null || Json.Str(d, "lobby") != lobbyId || Json.Str(d, "data") == null) throw new IOException("history recovery record unreadable");
            var file = FileOf(lobbyId); long start = Json.Long(d, "start", -1);
            var bytes = Encoding.UTF8.GetBytes(Json.Str(d, "data"));
            if (ReceiptIndex.Hash(bytes) != Json.Str(d, "data_sha256")) throw new IOException("history recovery checksum differs");
            if (start < 0 || Prefix(file, start) != Json.Str(d, "prefix")) throw new IOException("history changed during pending append");
            var inject = AtomicFile.FailureInjector; if (inject != null) { var e = inject(file); if (e != null) throw e; }
            using (var f = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                if (f.Length < start || f.Length > start + bytes.Length) throw new IOException("history recovery length differs");
                f.Position = start;
                // Only a prefix of this exact pending append may be repaired; never overwrite unrelated bytes.
                for (long i = 0, n = f.Length - start; i < n; i++) if (f.ReadByte() != bytes[(int)i]) throw new IOException("history pending bytes differ");
                f.Position = start; f.Write(bytes, 0, bytes.Length); f.SetLength(start + bytes.Length); f.Flush(true);
            }
            if (AppendCheckpoint != null) AppendCheckpoint("data");
            var appended = Json.Str(d, "data").Split('\n').Where(line => line.Length > 0).Select(line => FromLine(line, lobbyId) as ChatMessage).ToList();
            if (appended.Any(m => m == null || m.Id == null)) throw new IOException("pending message invalid");
            new ReceiptIndex(file, lobbyId).Reconcile(start, Json.Str(d, "prefix"), appended);
            var idx = LoadIndex();
            var entry = Json.Obj(idx.ContainsKey(lobbyId) ? idx[lobbyId] : null) ?? new Dictionary<string, object>();
            entry["name"] = Json.Str(d, "name"); entry["count"] = Json.Long(d, "count", 0); entry["last_utc"] = Json.Str(d, "last"); idx[lobbyId] = entry;
            AtomicFile.WriteAllText(IndexPath, Json.Write(idx));
            if (AppendCheckpoint != null) AppendCheckpoint("index");
            File.Delete(journal);
        }

        private Dictionary<string, object> LoadIndex()
        {
            var text = AtomicFile.ReadAllText(IndexPath);
            object o;
            if (text != null && Json.TryParse(text, out o) && o is Dictionary<string, object>) return (Dictionary<string, object>)o;
            if (text != null) File.Move(IndexPath, IndexPath + ".broken-" + Guid.NewGuid().ToString("N"));
            var rebuilt = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var file in Directory.GetFiles(_dir, "*.ndjson"))
            {
                string lobby = Path.GetFileNameWithoutExtension(file); long count = 0; DateTime last = DateTime.MinValue;
                foreach (var line in BoundedLines.Read(file))
                { var message = FromLine(line, lobby) as ChatMessage; if (message == null) continue; count++; if (message.TimestampUtc > last) last = message.TimestampUtc; }
                if (count > 0) rebuilt[lobby] = new Dictionary<string, object> { { "name", null }, { "count", count }, { "last_utc", Exchange.Iso(last) } };
            }
            if (rebuilt.Count > 0) AtomicFile.WriteAllText(IndexPath, Json.Write(rebuilt));
            return rebuilt;
        }

        /// <summary>Number of bytes read by the last LoadTail (used by checks that the whole file is not read).</summary>
        public long LastTailBytesRead;
        public bool LastReadLimited { get; private set; }

        public List<ChatMessage> LoadTail(string lobbyId, int countedWanted)
        {
            lock (_lock) RecoverAppend(lobbyId);
            var result = new MeowAccumulator(true);
            var path = FileOf(lobbyId);
            LastTailBytesRead = 0; LastReadLimited = false;
            if (!File.Exists(path)) return result.Messages;
            lock (_lock)
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long pos = fs.Length;
                    var pending = new List<byte>();
                    int counted = 0;
                    bool discarding = false;
                    const int block = 64 * 1024;
                    while (pos > 0 && counted < countedWanted && !result.Limited)
                    {
                        int len = (int)Math.Min(block, pos);
                        pos -= len;
                        var buf = new byte[len];
                        fs.Seek(pos, SeekOrigin.Begin);
                        int read = 0;
                        while (read < len) { int n = fs.Read(buf, read, len - read); if (n <= 0) break; read += n; }
                        LastTailBytesRead += read;
                        // prepend buf to pending and cut complete lines from the end
                        var merged = new byte[len + pending.Count];
                        Buffer.BlockCopy(buf, 0, merged, 0, len);
                        pending.CopyTo(merged, len);
                        int end = merged.Length;
                        for (int i = merged.Length - 1; i >= 0; i--)
                        {
                            if (merged[i] != (byte)'\n') continue;
                            if (end - i - 1 > 0)
                            {
                                if (!discarding && end - i - 1 <= ExchangeRetention.MaxLineBytes)
                                {
                                    var line = Encoding.UTF8.GetString(merged, i + 1, end - i - 1);
                                    if (AddParsed(line, lobbyId, result) && HistoryWindow.Counts(result.Messages[result.Messages.Count - 1])) counted++;
                                }
                                else LastReadLimited = true;
                                if (counted >= countedWanted || result.Limited) break;
                            }
                            discarding = false;
                            end = i;
                        }
                        if (discarding || end > ExchangeRetention.MaxLineBytes)
                        { pending.Clear(); discarding = true; LastReadLimited = true; }
                        else { pending = new List<byte>(end); for (int i = 0; i < end; i++) pending.Add(merged[i]); }
                    }
                    if (!discarding && !result.Limited && counted < countedWanted && pos == 0 && pending.Count > 0)
                    {
                        var line = Encoding.UTF8.GetString(pending.ToArray());
                        AddParsed(line, lobbyId, result);
                    }
                    if (result.Limited) LastReadLimited = true;
                }
            }
            return result.Ordered();
        }

        private static bool AddParsed(string line, string lobbyId, MeowAccumulator msgs)
        {
            // lines of other kinds (e.g. join/leave lines written by earlier builds) are skipped
            var m = FromLine(line.TrimEnd((char)13), lobbyId) as ChatMessage;
            if (m == null) return false;
            return msgs.Add(m);
        }

        public List<RoomSummary> ListRooms()
        {
            var idx = LoadIndex();
            var r = new List<RoomSummary>();
            foreach (var kv in idx)
            {
                var e = Json.Obj(kv.Value);
                if (e == null || !File.Exists(FileOf(kv.Key))) continue;
                DateTime last;
                Exchange.TryIso(Json.Str(e, "last_utc"), out last);
                r.Add(new RoomSummary { LobbyId = kv.Key, Name = Json.Str(e, "name"), LastUtc = last, MessageCount = (int)Json.Long(e, "count", 0) });
            }
            return r.OrderByDescending(x => x.LastUtc).ToList();
        }

        public void DeleteRoom(string lobbyId)
        {
            lock (_lock)
            {
                if (File.Exists(Pending(lobbyId))) File.Delete(Pending(lobbyId));
                var p = FileOf(lobbyId);
                if (File.Exists(p)) File.Delete(p);
                var idx = LoadIndex();
                if (idx.Remove(lobbyId)) AtomicFile.WriteAllText(IndexPath, Json.Write(idx));
            }
        }

        /// <summary>Removes records older than the retention period. Returns the number of removed lines.</summary>
        public int Cleanup(DateTime nowUtc, int retentionDays)
        {
            if (retentionDays <= 0) return 0;
            int removed = 0;
            lock (_lock)
            {
                foreach (var journal in Directory.GetFiles(_dir, "*.ndjson.pending.json"))
                {
                    object value;
                    if (!Json.TryParse(Encoding.UTF8.GetString(ExchangeFiles.ReadAllBytes(journal, MaxPendingBytes)), out value)) throw new IOException("pending history prevents retention");
                    var id = Json.Str(Json.Obj(value), "lobby"); if (id == null) throw new IOException("pending history has no lobby"); RecoverAppend(id);
                }
                var idx = LoadIndex();
                foreach (var file in Directory.GetFiles(_dir, "*.ndjson"))
                {
                    var lobbyId = Path.GetFileNameWithoutExtension(file);
                    int count = 0;
                    int changed = ExchangeRetention.RewriteFile(file, l =>
                    {
                        object o = FromLine(l, lobbyId);
                        DateTime t = o is ChatMessage ? ((ChatMessage)o).TimestampUtc : nowUtc;
                        if (Domain.Preferences.RetentionPolicy.IsExpired(t, nowUtc, retentionDays)) return true;
                        if (o is ChatMessage) count++;
                        return false;
                    });
                    if (changed == 0) continue;
                    removed += changed;
                    if (new FileInfo(file).Length == 0) { File.Delete(file); idx.Remove(lobbyId); continue; }
                    var e = Json.Obj(idx.ContainsKey(lobbyId) ? idx[lobbyId] : null);
                    if (e != null) e["count"] = (long)count;
                }
                AtomicFile.WriteAllText(IndexPath, Json.Write(idx));
            }
            return removed;
        }

        public List<SearchHit> SearchAll(string query, int max)
        {
            var hits = new List<SearchHit>();
            if (string.IsNullOrEmpty(query)) return hits;
            var q = TextNormalizer.Normalize(query, true, true);
            foreach (var room in ListRooms())
            {
                var path = FileOf(room.LobbyId);
                foreach (var l in BoundedLines.Read(path))
                {
                    var m = FromLine(l, room.LobbyId) as ChatMessage;
                    if (m == null) continue;
                    if (TextNormalizer.Normalize(m.Body, true, true).Contains(q) || TextNormalizer.Normalize(m.SenderName, true, true).Contains(q))
                    {
                        hits.Add(new SearchHit { LobbyId = room.LobbyId, RoomName = room.Name, Message = m });
                        if (hits.Count >= max) return hits;
                    }
                }
            }
            return hits;
        }
    }
}
