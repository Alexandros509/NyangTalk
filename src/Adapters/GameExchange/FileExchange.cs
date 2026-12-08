using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using NyangTalk.Adapters.Storage;
using NyangTalk.Application;
using NyangTalk.Domain.Conversation;
using NyangTalk.Domain.Lobby;
using NyangTalk.Domain.Sending;
using NyangTalk.Shared;

namespace NyangTalk.Adapters.GameExchange
{
    /// <summary>File-based exchange channel (40-SPEC 4장).</summary>
    public sealed partial class FileExchange : IGameExchange, IContextualGameExchange
    {
        private readonly string _dir;
        private readonly Dictionary<string, long> _offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _uncommitted = new Dictionary<string, long>(StringComparer.Ordinal);
        public const int MaxReadBytes = 256 * 1024, MaxLineBytes = 64 * 1024, MaxBatchLines = 256, ReceiptWindow = 8192;
        private readonly Dictionary<string, List<string>> _seen = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _skipping = new Dictionary<string, bool>(), _pendingSkipping = new Dictionary<string, bool>();
        public long DamagedRecords { get; private set; }
        public long LastReadBytes { get; private set; }
        private readonly byte[] _key;
        private readonly IDocumentStore _offsetStore;
        public DateTime? LastStatusFileTimeUtc;

        public FileExchange(string dir, IDocumentStore offsetStore)
        {
            _dir = dir;
            _offsetStore = offsetStore;
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(Path.Combine(dir, Exchange.OutboxDir));
            Directory.CreateDirectory(Path.Combine(dir, Exchange.ResultsDir));
            Directory.CreateDirectory(Path.Combine(dir, LobbyWire.Requests));
            Directory.CreateDirectory(Path.Combine(dir, LobbyWire.Results));
            _key = Exchange.NewKey();
            // A new session key each app start: requests from an earlier run (or anyone without this key) are refused.
            AtomicFile.WriteAllText(Path.Combine(dir, Exchange.SessionKeyFile), Convert.ToBase64String(_key));
            LoadOffsets();
        }

        public string Folder { get { return _dir; } }
        public byte[] SessionKey { get { return _key; } }

        // last stored message per file (time and the ids at that time): after the component trims a file and the app has
        // to read it from the start again, everything up to here is skipped (40-SPEC 1.2: no duplicates)
        private readonly Dictionary<string, long> _lastTicks = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _lastIds = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ChatMessage>> _batch = new Dictionary<string, List<ChatMessage>>(StringComparer.Ordinal);
        // the 64 bytes just before the stored offset: if they differ, the file was rewritten (trimmed) and is read again
        private readonly Dictionary<string, string> _tail = new Dictionary<string, string>(StringComparer.Ordinal);
        private const int TailBytes = 64;

        private static string TailAt(FileStream fs, long offset)
        {
            if (offset <= 0 || fs.Length < offset) return null;
            int n = (int)Math.Min(TailBytes, offset);
            var b = new byte[n];
            fs.Seek(offset - n, SeekOrigin.Begin);
            int read = 0;
            while (read < n) { int k = fs.Read(b, read, n - read); if (k <= 0) break; read += k; }
            return Convert.ToBase64String(b, 0, read);
        }

        private void LoadOffsets()
        {
            if (_offsetStore == null) return;
            string broken;
            var d = _offsetStore.Load("exchange-offsets", out broken);
            if (d == null) return;
            foreach (var kv in d)
            {
                if (kv.Value is long) _offsets[kv.Key] = (long)kv.Value;
                var o = kv.Value as IDictionary<string, object>;
                if (o == null) continue;
                object off, t, ids;
                if (o.TryGetValue("offset", out off) && off is long) _offsets[kv.Key] = (long)off;
                if (o.TryGetValue("last_ticks", out t) && t is long) _lastTicks[kv.Key] = (long)t;
                if (o.TryGetValue("last_ids", out ids) && ids is List<object>) _lastIds[kv.Key] = new HashSet<string>(((List<object>)ids).OfType<string>());
                object tail;
                if (o.TryGetValue("tail", out tail) && tail is string) _tail[kv.Key] = (string)tail;
                object seen, skipping;
                if (o.TryGetValue("seen_ids", out seen) && seen is List<object>) _seen[kv.Key] = ((List<object>)seen).OfType<string>().Take(ReceiptWindow).ToList();
                if (o.TryGetValue("skipping", out skipping) && skipping is bool) _skipping[kv.Key] = (bool)skipping;
            }
        }

        private void SaveOffsets()
        {
            if (_offsetStore == null) return;
            if (!_offsetStore.Save("exchange-offsets", _offsets.ToDictionary(kv => kv.Key, kv => (object)new Dictionary<string, object>
            {
                { "offset", kv.Value },
                { "last_ticks", _lastTicks.ContainsKey(kv.Key) ? _lastTicks[kv.Key] : 0L },
                { "last_ids", _lastIds.ContainsKey(kv.Key) ? _lastIds[kv.Key].Cast<object>().ToList() : new List<object>() },
                { "tail", _tail.ContainsKey(kv.Key) ? _tail[kv.Key] : null },
                { "seen_ids", _seen.ContainsKey(kv.Key) ? _seen[kv.Key].Cast<object>().ToList() : new List<object>() },
                { "skipping", _skipping.ContainsKey(kv.Key) && _skipping[kv.Key] }
            }))) throw new IOException("exchange checkpoint not saved");
        }

        /// <summary>Tells the game component how long to keep exchange lines (same period as the records).</summary>
        public void WriteRetention(int days)
        {
            AtomicFile.WriteAllText(Path.Combine(_dir, ExchangeRetention.SettingsFile), Json.Write(new Dictionary<string, object> { { "schema", Exchange.Schema }, { "retention_days", (long)days } }));
        }

        /// <summary>
        /// Trims expired lines from lobby files the app has fully read, only while the game is not writing (no status for
        /// 6 s). The component trims them itself while the game runs. Returns removed lines.
        /// </summary>
        public int TrimIdle(DateTime nowUtc, int days, bool gameActive)
        {
            if (days <= 0 || gameActive) return 0;
            int removed = 0;
            foreach (var path in Directory.GetFiles(_dir, "lobby-*.ndjson"))
            {
                var name = Path.GetFileName(path);
                long off; _offsets.TryGetValue(name, out off);
                if (new FileInfo(path).Length != off) continue; // not everything moved to the records yet
                removed += ExchangeRetention.TrimFile(path, nowUtc, days);
                _offsets[name] = new FileInfo(path).Length;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) _tail[name] = TailAt(fs, _offsets[name]);
            }
            SaveOffsets();
            return removed;
        }

        private Dictionary<string, object> ReadJson(string name)
        {
            string text;
            try { text = new UTF8Encoding(false, true).GetString(ExchangeFiles.ReadAllBytes(Path.Combine(_dir, name), name == Exchange.StatusFile ? 1024 * 1024 : ExchangeFiles.MaxControlBytes)); }
            catch (IOException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (DecoderFallbackException) { return null; }
            object o;
            if (text == null || !Json.TryParse(text, out o)) return null;
            return Json.Obj(o);
        }

        public StatusSnapshot ReadStatus()
        {
            var d = ReadJson(Exchange.StatusFile);
            if (d == null) return null;
            var s = new StatusSnapshot
            {
                Schema = Json.Str(d, "schema"),
                ProducerVersion = Json.Str(d, "producer_version"),
                Ready = Json.Bool(d, "ready", false),
                CanSend = Json.Bool(d, "can_send", false),
                CharLimit = (int)Json.Long(d, "char_limit", 0),
                Error = Json.Str(d, "error"),
                MySteamId = Json.Str(d, "my_steam_id") == "0" ? null : Json.Str(d, "my_steam_id")
            };
            DateTime w;
            s.WrittenUtc = Exchange.TryIso(Json.Str(d, "written_utc"), out w) ? w : DateTime.MinValue;
            var lobby = Json.Obj(d.ContainsKey("lobby") ? d["lobby"] : null);
            if (lobby != null && Json.Str(lobby, "id") != null)
            {
                s.Lobby = new LobbyInfo
                {
                    LobbyId = Json.Str(lobby, "id"), Name = Json.Str(lobby, "name"), Code = Json.Str(lobby, "code"),
                    CodeHidden = Json.Bool(lobby, "code_hidden", false), MemberCount = (int)Json.Long(lobby, "member_count", 0)
                };
            }
            s.GameSession = Json.Str(d, "game_session");
            _gameSession = s.GameSession;
            s.SendRequestVersion = (int)Json.Long(d, "request_version", 1);
            s.LobbyCommandVersion = (int)Json.Long(d, "lobby_command_version", 0);
            s.CanJoinLobby = Json.Bool(d, "can_join_lobby", false);
            s.CanLeaveLobby = Json.Bool(d, "can_leave_lobby", false);
            s.LobbyControlSupported = Json.Bool(d, "lobby_control_supported", false);
            s.LobbyOperationId = Json.Str(d, "lobby_action_id"); s.LobbyOperationPhase = Json.Str(d, "lobby_action_phase");
            if (s.SendRequestVersion < Exchange.RequestVersion) { s.CanSend = false; s.NeedsSendUpdate = true; }
            if (d.ContainsKey("chat_events") && d["chat_events"] != null) s.ChatEvents = Json.Long(d, "chat_events", 0);
            s.RecordingReported = d.ContainsKey("recording_pending") && d.ContainsKey("recording_written") && d.ContainsKey("recording_rejected");
            s.RecordingPending = Json.Long(d, "recording_pending", 0);
            s.RecordingBytes = Json.Long(d, "recording_bytes", 0);
            s.RecordingWritten = Json.Long(d, "recording_written", 0);
            s.RecordingRejected = Json.Long(d, "recording_rejected", 0);
            s.RecordingError = Json.Str(d, "recording_error");
            if (d.ContainsKey("room_event_sequence")) s.RoomEvents = Json.Long(d, "room_event_sequence", 0);
            var emotes = Json.Obj(d.ContainsKey("emotes") ? d["emotes"] : null);
            if (emotes != null)
                foreach (var kv in emotes)
                {
                    var e = Json.Obj(kv.Value);
                    if (e == null) continue;
                    var f = Json.Str(e, "file");
                    s.Emotes[kv.Key] = new EmoteInfo { File = f == null ? null : Path.Combine(_dir, f.Replace('/', '\\')), Name = Json.Str(e, "name"), GivenUp = Json.Bool(e, "given_up", false) };
                }
            var chest = Json.Obj(d.ContainsKey("chest") ? d["chest"] : null);
            if (chest != null) { s.ChestState = Json.Str(chest, "state"); s.ChestReason = Json.Str(chest, "reason"); }
            var areas = Json.Obj(d.ContainsKey("areas") ? d["areas"] : null);
            if (areas != null) foreach (var kv in areas) if (kv.Value is bool) s.Areas[kv.Key] = (bool)kv.Value;
            return s;
        }

        public List<ChatMessage> ReadNewMessages(string lobbyId)
        {
            var name = Exchange.LobbyFile(lobbyId);
            var path = Path.Combine(_dir, name);
            var result = new List<ChatMessage>();
            if (!File.Exists(path)) return result;
            long offset;
            _offsets.TryGetValue(name, out offset);
            byte[] chunk; bool skipping; _skipping.TryGetValue(name, out skipping);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                string tail;
                // file was trimmed or replaced (shorter, or different bytes before the stored position): start over,
                // skipping what was already stored
                if (fs.Length < offset || (offset > 0 && _tail.TryGetValue(name, out tail) && tail != null && TailAt(fs, offset) != tail)) { offset = 0; skipping = false; }
                if (fs.Length == offset) return result;
                fs.Seek(offset, SeekOrigin.Begin);
                chunk = new byte[(int)Math.Min(MaxReadBytes, fs.Length - offset)];
                int read = 0;
                while (read < chunk.Length) { int n = fs.Read(chunk, read, chunk.Length - read); if (n <= 0) break; read += n; }
                if (read < chunk.Length) Array.Resize(ref chunk, read);
            }
            LastReadBytes = chunk.Length;
            List<string> seen; _seen.TryGetValue(name, out seen);
            var receipts = new HashSet<string>(seen ?? new List<string>(), StringComparer.Ordinal);
            int begin = 0, consumed = 0, lines = 0;
            var strict = new UTF8Encoding(false, true);
            for (int end = 0; end < chunk.Length && lines < MaxBatchLines; end++)
            {
                if (chunk[end] != (byte)'\n') continue;
                int length = end - begin; lines++;
                if (skipping) skipping = false;
                else if (length > 0)
                {
                    ChatMessage m = null;
                    if (length <= MaxLineBytes)
                    {
                        try { m = ParseMessageLine(strict.GetString(chunk, begin, length).TrimEnd('\r'), lobbyId); }
                        catch (DecoderFallbackException) { }
                    }
                    if (m == null || string.IsNullOrEmpty(m.Id) || m.LobbyId != lobbyId) Quarantine(name, offset + begin, chunk, begin, length, length > MaxLineBytes ? "oversized" : "invalid-record");
                    else if (!receipts.Contains(m.Id)) { result.Add(m); receipts.Add(m.Id); }
                }
                begin = consumed = end + 1;
            }
            // A bounded fragment of an overlong line is quarantined and discarded up to its eventual newline.
            if (lines < MaxBatchLines && chunk.Length - begin > MaxLineBytes)
            {
                Quarantine(name, offset + begin, chunk, begin, chunk.Length - begin, "oversized-fragment");
                consumed = chunk.Length; skipping = true;
            }
            if (consumed == 0) return result;
            _uncommitted[name] = offset + consumed; _pendingSkipping[name] = skipping;
            _batch[name] = result;
            return result;
        }

        private void Quarantine(string file, long offset, byte[] bytes, int begin, int length, string reason, long sourceLength = -1)
        {
            int sample = Math.Min(length, MaxLineBytes); var raw = new byte[sample]; Buffer.BlockCopy(bytes, begin, raw, 0, sample);
            long total = sourceLength < 0 ? length : sourceLength;
            string digest; using (var sha = SHA256.Create()) digest = BitConverter.ToString(sha.ComputeHash(raw)).Replace("-", "");
            var folder = Path.Combine(_dir, "quarantine"); Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, file + "-" + offset + "-" + digest + ".json");
            if (File.Exists(path)) return;
            // Retention is explicit in each record; oversized input preserves a sample and its full fragment length.
            foreach (var old in Directory.GetFiles(folder, "*.json").OrderBy(File.GetCreationTimeUtc).Take(Math.Max(0, Directory.GetFiles(folder, "*.json").Length - 127))) File.Delete(old);
            AtomicFile.WriteAllText(path, Json.Write(new Dictionary<string, object> {
                { "file", file }, { "offset", offset }, { "length", total }, { "reason", reason },
                { "sample_base64", Convert.ToBase64String(raw) }, { "sample_truncated", sample < total }, { "retained_records", 128L }
            }));
            DamagedRecords++;
        }

        public void CommitRead(string lobbyId)
        {
            var name = Exchange.LobbyFile(lobbyId);
            long next;
            if (!_uncommitted.TryGetValue(name, out next)) return;
            _offsets[name] = next;
            bool skipping; if (_pendingSkipping.TryGetValue(name, out skipping)) _skipping[name] = skipping;
            _uncommitted.Remove(name);
            try
            {
                using (var fs = new FileStream(Path.Combine(_dir, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    _tail[name] = TailAt(fs, next);
            }
            catch (IOException) { _tail.Remove(name); }
            List<ChatMessage> batch;
            if (_batch.TryGetValue(name, out batch) && batch.Count > 0)
            {
                List<string> seen; if (!_seen.TryGetValue(name, out seen)) _seen[name] = seen = new List<string>();
                foreach (var m in batch) if (!seen.Contains(m.Id)) seen.Add(m.Id);
                if (seen.Count > ReceiptWindow) seen.RemoveRange(0, seen.Count - ReceiptWindow);
                var max = batch.Max(m => m.TimestampUtc.Ticks);
                long prev; _lastTicks.TryGetValue(name, out prev);
                if (max > prev) { _lastTicks[name] = max; _lastIds[name] = new HashSet<string>(); }
                if (max >= prev) foreach (var m in batch.Where(m => m.TimestampUtc.Ticks == max)) _lastIds[name].Add(m.Id);
            }
            _batch.Remove(name);
            SaveOffsets();
        }

        public static ChatMessage ParseMessageLine(string line, string lobbyId)
        {
            object o;
            if (!Json.TryParse(line, out o)) return null;
            var d = Json.Obj(o);
            if (d == null) return null;
            var schema = Json.Str(d, "schema");
            var checksum = Json.Str(d, "record_sha256");
            if (checksum != null && checksum != Exchange.MessageChecksum(d)) return null;
            if (schema == null || !schema.StartsWith("1.", StringComparison.Ordinal)) return null; // unknown MAJOR: not read
            DateTime t;
            if (!Exchange.TryIso(Json.Str(d, "time_utc"), out t)) return null;
            var kind = Json.Str(d, "kind");
            return new ChatMessage
            {
                Id = Json.Str(d, "id"), LobbyId = Json.Str(d, "lobby_id") ?? lobbyId, SenderId = Json.Str(d, "sender_id"),
                SenderName = Json.Str(d, "sender_name"), Body = Json.Str(d, "body") ?? "",
                Kind = kind == "emote" ? MessageKind.Emote : (kind == "text" || kind == null ? MessageKind.Text : MessageKind.Other),
                EmoteId = Json.Str(d, "emote_id"), TimestampUtc = t, IsMine = Json.Bool(d, "mine", false), GameSession = Json.Str(d, "game_session"), EventSequence = Json.Long(d, "event_sequence", 0)
            };
        }

        public ParticipantsSnapshot ReadParticipants()
        {
            var d = ReadJson(Exchange.ParticipantsFile);
            if (d == null) return null;
            var s = new ParticipantsSnapshot { LobbyId = Json.Str(d, "lobby_id"), Readable = Json.Bool(d, "readable", false) };
            var l = Json.List(d, "members");
            if (l != null)
                foreach (var o in l)
                {
                    var m = Json.Obj(o);
                    if (m == null) continue;
                    s.Members.Add(new Participant { SteamId = Json.Str(m, "steam_id"), Name = Json.Str(m, "name"), IsOwner = Json.Bool(m, "owner", false), IsMe = Json.Bool(m, "me", false) });
                }
            return s;
        }

        public List<AppearanceRow> ReadAppearance()
        {
            var r = new List<AppearanceRow>();
            var d = ReadJson(Exchange.AppearanceFile);
            var l = Json.List(d, "members");
            if (l == null) return r;
            foreach (var o in l)
            {
                var m = Json.Obj(o);
                if (m == null) continue;
                var p = Json.Str(m, "portrait");
                r.Add(new AppearanceRow { SteamId = Json.Str(m, "steam_id"), Skin = Json.Str(m, "skin"), Hat = Json.Str(m, "hat"), PortraitFile = p == null ? null : Path.Combine(_dir, p.Replace('/', '\\')) });
            }
            return r;
        }

        public void WriteSendRequest(string requestId, string lobbyId, string text, DateTime nowUtc)
        {
            WriteSendRequest(requestId, lobbyId, text, nowUtc, _gameSession);
        }

        public void WriteSendRequest(string requestId, string lobbyId, string text, DateTime nowUtc, string gameSession)
        {
            var req = Exchange.MakeRequest(_key, requestId, lobbyId, text, nowUtc, gameSession);
            if (BackgroundWrites)
            {
                lock (_writeGate) { if (_sendQueue.Count >= 16) throw new IOException("send queue full"); _sendQueue.Enqueue(req); }
                return;
            }
            AtomicFile.WriteAllText(Path.Combine(_dir, Exchange.OutboxDir, requestId + ".json"), Json.Write(req));
        }

        private string _gameSession;

        public List<SendResultRow> ReadResults()
        {
            var r = new List<SendResultRow>();
            lock (_writeGate) { r.AddRange(_writeResults); _writeResults.Clear(); }
            var dir = Path.Combine(_dir, Exchange.ResultsDir);
            if (!Directory.Exists(dir)) return r;
            foreach (var f in Directory.EnumerateFiles(dir, "*.json").Take(MaxBatchLines))
            {
                byte[] raw;
                try { if (!ExchangeFiles.TryReadAllBytes(f, out raw)) continue; }
                catch (InvalidDataException)
                {
                    using (var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    { raw = new byte[MaxLineBytes]; int n = stream.Read(raw, 0, raw.Length); Quarantine(Path.GetFileName(f), 0, raw, 0, n, "oversized-result", stream.Length); }
                    File.Delete(f); continue;
                }
                catch (IOException) { continue; }
                string text = null;
                try { text = new UTF8Encoding(false, true).GetString(raw); } catch (DecoderFallbackException) { }
                object o;
                var d = text != null && Json.TryParse(text, out o) ? Json.Obj(o) : null;
                if (d == null || (Json.Long(d, "request_version", 1) >= Exchange.RequestVersion && Json.Str(d, "request_id") != Path.GetFileNameWithoutExtension(f)))
                { Quarantine(Path.GetFileName(f), 0, raw, 0, raw.Length, "invalid-result"); File.Delete(f); continue; }
                var session = Json.Str(d, "game_session");
                if (Json.Long(d, "request_version", 1) >= Exchange.RequestVersion && session != _gameSession) { File.Delete(f); continue; }
                var kind = Json.Str(d, "result");
                // anything not clearly delivered/rejected is "확인 못 함", never shown as a firm result
                SendResultKind k = kind == "delivered" ? SendResultKind.Delivered : (kind == "rejected" ? SendResultKind.Rejected : (kind == "filtered" ? SendResultKind.Filtered : SendResultKind.Timeout));
                r.Add(new SendResultRow { RequestId = Json.Str(d, "request_id"), Kind = k, Reason = Json.Str(d, "reason") });
                try { File.Delete(f); } catch (IOException) { }
            }
            return r;
        }

        private long _chestLogOffset = -1;
        private bool _chestLogSkipping;

        /// <summary>New lines of the game component's chest log since the last call (first call skips old lines).</summary>
        public List<ChestLogRow> ReadChestLog()
        {
            var r = new List<ChestLogRow>();
            var p = Path.Combine(_dir, Exchange.ChestLogFile);
            if (!File.Exists(p)) { _chestLogOffset = 0; return r; }
            using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (_chestLogOffset < 0 || fs.Length < _chestLogOffset) { _chestLogOffset = fs.Length; _chestLogSkipping = false; return r; }
                if (fs.Length == _chestLogOffset) return r;
                fs.Seek(_chestLogOffset, SeekOrigin.Begin);
                var buf = new byte[(int)Math.Min(MaxReadBytes, fs.Length - _chestLogOffset)];
                int read = fs.Read(buf, 0, buf.Length);
                if (read == 0) return r;
                int last = Array.LastIndexOf(buf, (byte)'\n', read - 1);
                if (last < 0)
                {
                    if (read == MaxReadBytes) { _chestLogOffset += read; _chestLogSkipping = true; }
                    return r;
                }
                _chestLogOffset += last + 1;
                int begin = _chestLogSkipping ? Array.IndexOf(buf, (byte)'\n', 0, last + 1) + 1 : 0;
                _chestLogSkipping = false;
                foreach (var line in Encoding.UTF8.GetString(buf, begin, last + 1 - begin).Split('\n'))
                {
                    object o;
                    if (line.Length == 0 || line.Length > MaxLineBytes || !Json.TryParse(line, out o)) continue;
                    var d = Json.Obj(o);
                    DateTime t;
                    Exchange.TryIso(Json.Str(d, "time_utc"), out t);
                    r.Add(new ChestLogRow { TimeUtc = t, Kind = Json.Str(d, "kind"), Member = Json.Str(d, "member"), Called = Json.Bool(d, "called", false), Reason = Json.Str(d, "reason") });
                }
            }
            return r;
        }

        public void WritePermit(IDictionary<string, object> permit, DateTime nowUtc)
        {
            var d = new Dictionary<string, object>(permit, StringComparer.Ordinal);
            d["schema"] = Exchange.Schema;
            d["written_utc"] = Exchange.Iso(nowUtc);
            if (BackgroundWrites) { lock (_writeGate) _pendingPermit = d; return; }
            AtomicFile.WriteAllText(Path.Combine(_dir, Exchange.PermitFile), Json.Write(d));
        }

        public volatile bool BackgroundWrites;
        public Func<DateTime> UtcNow = () => DateTime.UtcNow;
        private readonly object _writeGate = new object();
        private readonly Queue<Dictionary<string, object>> _sendQueue = new Queue<Dictionary<string, object>>();
        private readonly List<SendResultRow> _writeResults = new List<SendResultRow>();
        private Dictionary<string, object> _pendingPermit;
        public string LastPermitError { get; private set; }
        public void DrainWrites(CancellationToken cancel)
        {
            DrainLobbyWrites(cancel);
            Dictionary<string, object> permit;
            lock (_writeGate) { permit = _pendingPermit; _pendingPermit = null; }
            if (permit != null)
            {
                cancel.ThrowIfCancellationRequested();
                try { AtomicFile.WriteAllText(Path.Combine(_dir, Exchange.PermitFile), Json.Write(permit)); LastPermitError = null; }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    LastPermitError = ex.GetType().Name;
                    lock (_writeGate) { if (_pendingPermit == null) _pendingPermit = permit; }
                }
            }
            for (int i = 0; i < 4; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Dictionary<string, object> request;
                lock (_writeGate) { if (_sendQueue.Count == 0) break; request = _sendQueue.Dequeue(); }
                var id = Json.Str(request, "request_id");
                try
                {
                    var st = ReadStatus(); DateTime expires;
                    string reason = st == null || st.GameSession != Json.Str(request, "game_session") ? "WrongGame"
                        : st.Lobby == null || st.Lobby.LobbyId != Json.Str(request, "lobby_id") ? "WrongLobby"
                        : !Exchange.TryIso(Json.Str(request, "expires_utc"), out expires) || UtcNow() > expires ? "Expired" : null;
                    if (reason != null) { lock (_writeGate) _writeResults.Add(new SendResultRow { RequestId = id, Kind = SendResultKind.Rejected, Reason = reason }); continue; }
                    cancel.ThrowIfCancellationRequested();
                    AtomicFile.WriteAllText(Path.Combine(_dir, Exchange.OutboxDir, id + ".json"), Json.Write(request));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    lock (_writeGate) _writeResults.Add(new SendResultRow { RequestId = id, Kind = SendResultKind.Timeout, Reason = "write-failed" });
                }
            }
        }
    }
}
