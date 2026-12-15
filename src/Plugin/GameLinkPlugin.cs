using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;
using NyangTalk.Shared;
using UnityEngine;

namespace NyangTalk.GameLink
{
    /// <summary>
    /// NyangTalk game component (BepInEx 5 plugin, connection method A, 40-SPEC 2장).
    /// Reads chat, lobby, participants and looks; forwards send requests from the app. It does not change the game
    /// screen or game state except sending requested chat and opening chests under the app's fresh, session-bound permit.
    /// Every callback is isolated from exceptions.
    /// </summary>
    [BepInPlugin("local.nyangtalk.gamelink", "NyangTalk GameLink", Version)]
    public sealed partial class GameLinkPlugin : BaseUnityPlugin
    {
        public const string Version = Exchange.ComponentVersion;
        private ContractRuntime _c;
        private string _dir;
        private float _next;
        private bool _hooked;
        private string _lobbyId;
        private int _seq;
        private long _chatEvents;
        private BufferedExchangeWriter _messageWriter;
        private long _lastWriterRejected;
        private string _lastWriterError, _lastMaintenanceError;
        private readonly Dictionary<string, long> _roomSequences = new Dictionary<string, long>();
        private readonly Dictionary<ulong, string> _names = new Dictionary<ulong, string>();
        private readonly HashSet<string> _currentMembers = new HashSet<string>();
        private readonly ComponentErrors _errors = new ComponentErrors();

        // ---------------------------------------------------------------- diagnostics
        // The BepInEx disk log reaches its file only in 1024-character chunks and is not flushed when this game exits, so
        // component faults were invisible. This file in the exchange folder is opened, written and closed for every line.
        public const string DiagFile = "component-diag.log";
        private const long DiagMaxBytes = 256 * 1024;
        private long _diagBytes;
        private readonly object _diagGate = new object();
        private bool _updateSeen;
        private float _nextAlive;
        private SpeechTrace _speechTrace;
        private Component _probeSpeech;
        private float _nextSpeechProbe;
        private bool _speechProbeFailed;

        private void Diag(string line)
        {
            lock (_diagGate)
            try
            {
                if (_dir == null || _diagBytes > DiagMaxBytes) return;
                var bytes = new UTF8Encoding(false).GetBytes(Exchange.Iso(DateTime.UtcNow) + " " + line + "\n");
                using (var fs = new FileStream(Path.Combine(_dir, DiagFile), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) fs.Write(bytes, 0, bytes.Length);
                _diagBytes += bytes.Length;
            }
            catch (Exception) { }   // diagnostics must never disturb the game
        }

        private void OnEnable() { if (_automationContract != null) StartAutomationValidation(_automationContract); Diag("OnEnable"); }
        private void OnDisable() { Safe("unhook", ReleaseRuntime); Diag("OnDisable"); }
        private void OnDestroy() { Safe("unhook", ReleaseRuntime); Safe("emote-repair-close", CloseEmoteRepairScan); if (_messageWriter != null) _messageWriter.Complete(0); Diag("OnDestroy"); }
        private void OnApplicationQuit()
        {
            if (_messageWriter == null) return;
            bool finished = _messageWriter.Complete(250); var writer = _messageWriter.Snapshot();
            if (!finished || writer.Pending > 0 || writer.Rejected > 0 || writer.Error != null)
                Diag("recording shutdown pending=" + writer.Pending + " rejected=" + writer.Rejected + " error=" + (writer.Error ?? "none"));
        }

        private void Awake()
        {
            try
            {
                _dir = Exchange.DefaultFolder();
                Directory.CreateDirectory(_dir);
                try { DiagnosticArchive.Reset(Path.Combine(_dir, DiagFile), (int)DiagMaxBytes); }
                catch (Exception ex)
                {
                    Logger.LogWarning("diagnostic archive unavailable: " + ex.GetType().Name);
                    try { _diagBytes = new FileInfo(Path.Combine(_dir, DiagFile)).Length; }
                    catch (IOException) { _diagBytes = DiagMaxBytes + 1; }
                    catch (UnauthorizedAccessException) { _diagBytes = DiagMaxBytes + 1; }
                }
                Diag("Awake " + Version);
                var here = Path.GetDirectoryName(Info.Location);
                var contract = ContractFile.Parse(Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(here, "contract.json"))));
                _c = new ContractRuntime(contract);
                StartAutomationValidation(contract);
                PrepareCatalog();
                Directory.CreateDirectory(_dir);
                Directory.CreateDirectory(Path.Combine(_dir, Exchange.OutboxDir));
                Directory.CreateDirectory(Path.Combine(_dir, Exchange.ResultsDir));
                Directory.CreateDirectory(Path.Combine(_dir, LobbyWire.Requests));
                Directory.CreateDirectory(Path.Combine(_dir, LobbyWire.Results));
                _messageWriter = new BufferedExchangeWriter(_dir);
                Logger.LogInfo("NyangTalk GameLink " + Version + " ready; exchange: " + _dir);
                Diag("Awake done; areas=" + _c.Areas.Count + " error=" + (_errors.Error ?? "none"));
            }
            catch (Exception ex) { _errors.Set("init", ex.GetType().Name); Logger.LogError(ex); Diag("Awake failed: " + DiagnosticError(ex)); }
        }

        private void Update()
        {
            if (!_updateSeen) { _updateSeen = true; Diag("first Update t=" + Time.unscaledTime); }
            ObserveOwnBubble();
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 1f;
            if (Time.unscaledTime >= _nextAlive) { _nextAlive = Time.unscaledTime + 30f; Diag("alive hooked=" + _hooked + " lobby=" + (_lobbyId == null ? "none" : "present") + " error=" + (_errors.Error ?? "none")); }
            if (_c == null)
            {
                // start failed: still report it so the app does not wait forever
                Safe("status", () => { if (_dir != null) { var d = Exchange.Header(Version); d["written_utc"] = Exchange.Iso(DateTime.UtcNow); d["ready"] = false; d["lobby"] = null; d["can_send"] = false; d["error"] = _errors.Error; d["areas"] = new Dictionary<string, object>(); Directory.CreateDirectory(_dir); WriteAtomic(Exchange.StatusFile, Json.Write(d)); } });
                return;
            }
            Safe("resolve", () => { if (_c.Areas.Count == 0 || !_hooked) _c.ResolveAll(); });
            Safe("hook", Hook);
            Safe("send-observer", EnsureNetworkObserver);
            Safe("recording", ReportWriter);
            Safe("trim", TrimDaily);
            Safe("lobby", WriteLobby);
            Safe("lobby-control", ProcessLobbyCommands);
            Safe("outbox", ProcessOutbox);
            Safe("chest", ChestTick);
            // The status file is the app's only sign of life: when the full status cannot be built, a minimal one still goes
            // out (time, session, the fault), so the app shows the component error instead of "disconnected".
            if (!_errors.Run("status", WriteStatus, ex => { Logger.LogWarning("status failed: " + ex.Message); Diag("status failed: " + DiagnosticError(ex)); }))
                Safe("status-min", WriteMinimalStatus);
        }

        private void WriteMinimalStatus()
        {
            // the last full status keeps the room name, my Steam ID and the areas, so the app's header, echo matching and
            // area notices stay as they were; only time, readiness and the fault change
            var d = _lastFullStatus == null ? Exchange.Header(Version) : new Dictionary<string, object>(_lastFullStatus);
            d["written_utc"] = Exchange.Iso(DateTime.UtcNow);
            d["ready"] = false;
            object last;
            var lastLobby = d.TryGetValue("lobby", out last) ? last as Dictionary<string, object> : null;
            object lastId = null;
            bool sameRoom = lastLobby != null && lastLobby.TryGetValue("id", out lastId) && (lastId as string) == _lobbyId;
            d["lobby"] = _lobbyId == null ? null : (sameRoom ? lastLobby : new Dictionary<string, object> { { "id", _lobbyId } });
            d["can_send"] = false;
            d["hooked"] = _hooked;
            d["chat_events"] = _chatEvents;
            AddWriterStatus(d);
            d["room_event_sequence"] = RoomSequence();
            d["subscription_generation"] = _subscriptions.Generation;
            d["error"] = _errors.Error;
            if (!d.ContainsKey("areas")) d["areas"] = new Dictionary<string, object>();
            d["game_session"] = _gameSession;
            WriteAtomic(Exchange.StatusFile, Json.Write(d));
        }

        private Dictionary<string, object> _lastFullStatus;

        private DateTime _nextTrim = DateTime.MinValue;

        /// <summary>40-SPEC 1.2: keeps writing chat even when the app is closed, and removes lines older than the user's period.</summary>
        private void TrimDaily()
        {
            if (DateTime.UtcNow < _nextTrim) return;
            var directory = _dir; var now = DateTime.UtcNow;
            if (_messageWriter == null) return;
            if (_messageWriter.ScheduleMaintenance(interrupted =>
            {
                int days = ExchangeRetention.ReadDays(directory, 30);
                if (days <= 0) return true;
                foreach (var file in Directory.EnumerateFiles(directory, "lobby-*.ndjson"))
                {
                    if (interrupted()) return false;
                    ExchangeRetention.TrimFile(file, now, days, interrupted);
                    if (interrupted()) return false;
                }
                return true;
            })) _nextTrim = now.AddDays(1);
        }

        private void ReportWriter()
        {
            if (_messageWriter == null) return;
            var writer = _messageWriter.Snapshot();
            if (writer.Rejected != _lastWriterRejected)
            { Diag("recording overflow rejected=" + writer.Rejected + " pending=" + writer.Pending); _lastWriterRejected = writer.Rejected; }
            if (writer.Error != _lastWriterError)
            { Diag("recording error=" + (writer.Error ?? "none")); _lastWriterError = writer.Error; }
            if (writer.MaintenanceError != _lastMaintenanceError)
            { Diag("retention error=" + (writer.MaintenanceError ?? "none")); _lastMaintenanceError = writer.MaintenanceError; }
            if (writer.Error == null) _errors.Clear("chat-file");
            else _errors.Set("chat-file", writer.Error);
        }

        private void Safe(string what, Action a)
        {
            _errors.Run(what, a, ex => { Logger.LogWarning(what + " failed: " + ex.Message); Diag(what + " failed: " + DiagnosticError(ex)); });
        }
        private static string DiagnosticError(Exception ex) { return ex.GetType().Name + " code=" + (ex.HResult & 0xffff); }

        // ---------------------------------------------------------------- receive

        private void Hook()
        {
            _hooked = false;
            if (!_c.Areas.ContainsKey("ChatReceive") || !_c.Areas["ChatReceive"]) { _subscriptions.Dispose(); return; }
            var mp = _c.Get("mp.instance", null);
            var idType = _c.TypeOf("steamid.value");
            var chatBus = mp == null ? null : _c.Get("mp.chatBus", mp);
            var list = chatBus == null ? null : _c.Get("bus.global", chatBus) as IList;
            if (_chatCallback == null && idType != null) _chatCallback = ContractRuntime.MakeAction(this, "OnChat", idType, typeof(string));
            var emoteType = _c.TypeOf("emote.message");
            if (_emoteCallback == null && idType != null && emoteType != null) _emoteCallback = ContractRuntime.MakeAction(this, "OnEmote", idType, emoteType);
            var emoteBus = mp != null && _c.Has("mp.emoteBus") ? _c.Get("mp.emoteBus", mp) : null;
            var elist = emoteBus == null ? null : _c.Get("bus.global", emoteBus) as IList;
            long before = _subscriptions.Generation;
            _hooked = _subscriptions.Rebind(mp, list, elist, _chatCallback, _emoteCallback);
            if (before != _subscriptions.Generation) Diag("chat subscription generation=" + _subscriptions.Generation + " hooked=" + _hooked);
        }

        private void EnsureNetworkObserver()
        {
            if (_network == null && DateTime.UtcNow >= _nextObserverTry)
            {
                _nextObserverTry = DateTime.UtcNow.AddSeconds(30);
                var observer = new NetworkObserver();
                try { observer.Install(_c.Method("mp.sendSpeech")); _network = observer; Diag("network send observer ready"); }
                catch (Exception ex) { observer.Dispose(); Diag("network observer unavailable: " + ex.GetType().Name); }
            }
        }

        private readonly BusSubscription _subscriptions = new BusSubscription();
        private Delegate _chatCallback, _emoteCallback;
        private NetworkObserver _network;
        private DateTime _nextObserverTry;
        private void ReleaseHooks()
        {
            _subscriptions.Dispose(); _hooked = false;
            _nextObserverTry = DateTime.MinValue;
            if (_network != null) { _network.Dispose(); _network = null; }
        }
        private void ReleaseRuntime()
        {
            if (_lobbyRuntime != null) { _lobbyRuntime.Dispose(); _lobbyRuntime = null; }
            ReleaseHooks();
            lock (_automationLock) { _automationGeneration++; if (_automationValidation != null) { _automationValidation.Dispose(); _automationValidation = null; } }
        }

        private ulong IdOf(object steamId)
        {
            var v = steamId == null ? null : _c.Get("steamid.value", steamId);
            return v is ulong ? (ulong)v : 0UL;
        }

        private ulong MyId()
        {
            var me = _c.Get("user.me", null);
            var v = me == null ? null : _c.Get("user.steamId", me);
            return v is ulong ? (ulong)v : 0UL;
        }

        // Called by the game's bus on the main thread. Must never throw into the game.
        private void OnChat<TId>(TId sender, string text)
        {
            Safe("chat-write", () => Record(IdOf(sender), text ?? "", "text", null));
        }

        private void OnEmote<TId, TEmote>(TId sender, TEmote message)
        {
            Safe("emote-write", () => {
                var item = _c.Get("emote.itemId", message);
                if (!(item is int)) throw new InvalidDataException("emote item id unavailable");
                int emote = (int)item;
                Record(IdOf(sender), "emote:" + emote, "emote", emote.ToString()); RequestEmotePicture(emote);
            });
        }

        private void Record(ulong sender, string body, string kind, string emoteId)
        {
            // A game-side room switch can precede the next periodic status write.
            var actual = CurrentLobby();
            _lobbyId = actual == null ? null : IdOf(_c.Get("lobby.steamId", actual)).ToString();
            if (_lobbyId == null) return;
            _chatEvents++;   // reported in status as chat_events (95-SPEC 2.4), counted before the write so a failed write shows
            ulong me = MyId();
            // "mine" only when my own Steam ID is known and equals the sender (50-SPEC 7장: no guessing)
            bool mine = sender != 0 && me != 0 && sender == me;
            string name;
            if (!_names.TryGetValue(sender, out name)) name = sender.ToString();
            AppendMessage(sender, name, body, kind, emoteId, mine);
            if (mine)
            {
                try { SpeechDiagnostics().Network(body); }
                catch (Exception ex) { Diag("speech trace unavailable: " + ex.GetType().Name); }
            }
        }

        private void AppendMessage(ulong sender, string name, string body, string kind, string emoteId, bool mine)
        {
            var d = Exchange.Header(Version);
            long sequence; _roomSequences.TryGetValue(_lobbyId, out sequence); _roomSequences[_lobbyId] = ++sequence;
            d["event_sequence"] = sequence;
            d["id"] = _lobbyId + "-" + DateTime.UtcNow.Ticks + "-" + (++_seq);
            d["lobby_id"] = _lobbyId;
            d["sender_id"] = sender.ToString();
            d["sender_name"] = name;
            d["body"] = body;
            d["kind"] = kind;
            d["emote_id"] = emoteId;
            d["time_utc"] = Exchange.Iso(DateTime.UtcNow);
            d["mine"] = mine;
            d["game_session"] = _gameSession;
            d["record_sha256"] = Exchange.MessageChecksum(d);
            var line = Json.Write(d) + "\n";
            var bytes = new UTF8Encoding(false).GetBytes(line);
            if (_messageWriter == null) throw new IOException("Message writer unavailable");
            _messageWriter.Enqueue(Exchange.LobbyFile(_lobbyId), bytes);
        }

        // ---------------------------------------------------------------- lobby, participants, looks

        private object CurrentLobby()
        {
            var lobby = _c.Get("lobby.current", null);
            if (lobby == null) return null;
            var valid = _c.Get("lobby.isValid", lobby);
            return valid is bool && (bool)valid ? lobby : null;
        }

        private void WriteLobby()
        {
            var lobby = CurrentLobby();
            if (lobby == null) { _lobbyId = null; return; }
            _lobbyId = IdOf(_c.Get("lobby.steamId", lobby)).ToString();
            var members = _c.Get("lobby.members", lobby) as Array;
            var list = new List<object>();
            var looks = new List<object>();
            _currentMembers.Clear();
            bool readable = members != null && _c.Areas.ContainsKey("Participants") && _c.Areas["Participants"];
            if (readable)
            {
                foreach (var m in members)
                {
                    var user = _c.Get("member.user", m);
                    var idObj = user == null ? null : _c.Get("user.steamId", user);
                    ulong id = idObj is ulong ? (ulong)idObj : 0UL;
                    var name = user == null ? null : _c.Get("user.name", user) as string;
                    var isMe = user == null ? null : _c.Get("user.isMe", user);
                    var owner = _c.Get("member.isOwner", m);
                    if (id != 0 && name != null) _names[id] = name;
                    if (id != 0) _currentMembers.Add(id.ToString());
                    list.Add(new Dictionary<string, object> { { "steam_id", id.ToString() }, { "name", name }, { "owner", owner is bool && (bool)owner }, { "me", isMe is bool && (bool)isMe } });
                    if (_c.Areas.ContainsKey("Appearance") && _c.Areas["Appearance"])
                    {
                        var skin = _c.Get("member.skin", m); var hat = _c.Get("member.hat", m);
                        string portrait = null;
                        if (skin is int && hat is int) { try { portrait = PortraitFor(id.ToString(), (int)skin, (int)hat); } catch (Exception ex) { Logger.LogWarning("portrait: " + ex.Message); } }
                        looks.Add(new Dictionary<string, object> { { "steam_id", id.ToString() }, { "skin", skin == null ? null : skin.ToString() }, { "hat", hat == null ? null : hat.ToString() }, { "portrait", portrait } });
                    }
                }
            }
            var p = Exchange.Header(Version);
            p["lobby_id"] = _lobbyId; p["readable"] = readable; p["members"] = list;
            WriteAtomic(Exchange.ParticipantsFile, Json.Write(p));
            var a = Exchange.Header(Version);
            a["lobby_id"] = _lobbyId; a["members"] = looks;
            WriteAtomic(Exchange.AppearanceFile, Json.Write(a));
        }

        /// <summary>The code exactly as the game shows it, unless the owner hid it (40-SPEC 2장).</summary>
        private void LobbyCode(object lobby, out string code, out bool hidden)
        {
            code = null; hidden = false;
            var hideKey = _c.Get("lobbyIdDisplay.hideKey", null) as string;
            if (hideKey != null && _c.Has("lobby.data"))
            {
                var v = _c.Call("lobby.data", lobby, hideKey) as string;
                hidden = !string.IsNullOrEmpty(v) && v != "0" && !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
            }
            var displayType = _c.TypeOf("lobbyIdDisplay.type");
            if (displayType == null || !_c.Has("lobbyIdDisplay.codeText") || !_c.Has("tmp.text")) return;
            foreach (var o in Resources.FindObjectsOfTypeAll(displayType))
            {
                if (!InLoadedScene(o)) continue; // skip prefabs/assets: only what is on screen
                var txt = _c.Get("lobbyIdDisplay.codeText", o);
                var s = txt == null ? null : _c.Get("tmp.text", txt) as string;
                if (!string.IsNullOrEmpty(s)) { code = s.Trim(); return; }
            }
        }

        private static bool InLoadedScene(UnityEngine.Object o)
        {
            var c = o as Component;
            return c != null && c.gameObject.scene.isLoaded;
        }

        private Component MainSpeech()
        {
            var t = _c.TypeOf("speech.type");
            if (t == null || !_c.Has("speech.isMain")) return null;
            foreach (var o in Resources.FindObjectsOfTypeAll(t))
            {
                if (!InLoadedScene(o)) continue;
                var main = _c.Get("speech.isMain", o);
                var component = (Component)o;
                if (main is bool && (bool)main && component.gameObject.activeInHierarchy) return component;
            }
            return null;
        }

        private int CharLimit()
        {
            var speech = MainSpeech();
            if (speech == null || !_c.Has("speech.maxChars")) return 0;
            var value = _c.Get("speech.maxChars", speech);
            if (value is int && (int)value > 0) return (int)value;
            return 0;
        }

        private void WriteStatus()
        {
            var d = Exchange.Header(Version);
            d["written_utc"] = Exchange.Iso(DateTime.UtcNow);
            d["ready"] = _c.Areas.Count > 0;
            var lobby = CurrentLobby();
            if (lobby != null)
            {
                string code; bool hidden;
                LobbyCode(lobby, out code, out hidden);
                d["lobby"] = new Dictionary<string, object>
                {
                    { "id", _lobbyId }, { "name", _c.Get("lobby.name", lobby) as string }, { "code", code }, { "code_hidden", hidden },
                    { "member_count", Convert.ToInt64(_c.Get("lobby.memberCount", lobby) ?? 0) }
                };
            }
            else d["lobby"] = null;
            bool sendOk = _c.Areas.ContainsKey("ChatSend") && _c.Areas["ChatSend"];
            d["can_send"] = sendOk && lobby != null && MainSpeech() != null;
            d["lobby_command_version"] = (long)LobbyWire.Version;
            d["lobby_control_supported"] = _lobbyRuntime != null && _lobbyRuntime.Available;
            d["can_join_lobby"] = _lobbyRuntime != null && _lobbyRuntime.Available && MyId() != 0;
            d["can_leave_lobby"] = _lobbyRuntime != null && _lobbyRuntime.Available && lobby != null;
            d["lobby_action_id"] = _lobbyRuntime == null ? null : _lobbyRuntime.RequestId;
            d["lobby_action_phase"] = _lobbyRuntime == null ? null : _lobbyRuntime.Phase;
            d["char_limit"] = (long)CharLimit();
            var me = MyId();
            d["my_steam_id"] = me == 0 ? null : me.ToString();
            d["hooked"] = _hooked;
            d["chat_events"] = _chatEvents;
            AddWriterStatus(d);
            d["room_event_sequence"] = RoomSequence();
            d["subscription_generation"] = _subscriptions.Generation;
            d["error"] = _errors.Error;
            var areas = new Dictionary<string, object>();
            foreach (var kv in _c.Areas) areas[kv.Key] = kv.Value;
            if (!_hooked) areas["ChatReceive"] = false; // resolved but not yet listening: not "working"
            lock (_automationLock) if (_automationValidation == null || !_automationValidation.Supported) areas["Chest"] = false;
            d["areas"] = areas;
            d["game_session"] = _gameSession;
            d["emotes"] = EmoteStatus();
            d["chest"] = new Dictionary<string, object> { { "state", _chest.State }, { "reason", _chest.Reason } };
            WriteAtomic(Exchange.StatusFile, Json.Write(d));
            _lastFullStatus = d;
        }

        private void AddWriterStatus(Dictionary<string, object> status)
        {
            if (_messageWriter == null) return;
            var writer = _messageWriter.Snapshot();
            status["recording_pending"] = (long)writer.Pending;
            status["recording_bytes"] = (long)writer.BufferedBytes;
            status["recording_written"] = writer.Written;
            status["recording_rejected"] = writer.Rejected;
            status["recording_error"] = writer.Error;
        }

        // ---------------------------------------------------------------- send

        private long RoomSequence() { long value; return _lobbyId != null && _roomSequences.TryGetValue(_lobbyId, out value) ? value : 0; }

        private byte[] SessionKey()
        {
            var p = Path.Combine(_dir, Exchange.SessionKeyFile);
            if (!File.Exists(p)) return null;
            byte[] raw;
            if (!ExchangeFiles.TryReadAllBytes(p, out raw)) return null;
            try { return Convert.FromBase64String(Encoding.UTF8.GetString(raw).Trim()); } catch (FormatException) { return null; }
        }

        private void ProcessOutbox()
        {
            var dir = Path.Combine(_dir, Exchange.OutboxDir);
            var files = new List<string>();
            foreach (var file in Directory.EnumerateFiles(dir, "*.json")) { files.Add(file); if (files.Count == 4) break; }
            if (files.Count == 0) return;
            var key = SessionKey();
            if (key == null) return;
            int handled = 0;
            foreach (var f in files)
            {
                if (handled++ >= 4) break;
                byte[] raw;
                try { if (!ExchangeFiles.TryReadAllBytes(f, out raw, Exchange.MaxRequestBytes)) continue; File.Delete(f); }
                catch (InvalidDataException ex) { Diag("request too large: " + ex.GetType().Name); File.Delete(f); continue; }
                catch (IOException) { continue; }
                Dictionary<string, object> req;
                var fileId = Path.GetFileNameWithoutExtension(f);
                var check = Exchange.VerifyForGame(raw, key, DateTime.UtcNow, _gameSession, _lobbyId, fileId, _requests, out req);
                if (check != Exchange.RequestCheck.Ok)
                {
                    Diag("request refused id=" + fileId + " reason=" + check);
                    // A duplicate must not overwrite the first request's successful result.
                    if (req != null && Json.Str(req, "request_id") == fileId && Exchange.IsRequestId(fileId) && check != Exchange.RequestCheck.Duplicate)
                        WriteSendResult(fileId, "rejected", check.ToString());
                    continue;
                }
                var id = Json.Str(req, "request_id");
                var text = Json.Str(req, "text");
                string result = "delivered", reason = null;
                int limit = CharLimit();
                if (_lobbyId == null || Json.Str(req, "lobby_id") != _lobbyId) { result = "rejected"; reason = "not-in-lobby"; }
                else if (_lobbyRuntime != null && _lobbyRuntime.Changing) { result = "rejected"; reason = "lobby-changing"; }
                else if (limit > 0 && text.Length > limit) { result = "rejected"; reason = "too-long"; }
                else if (!_c.Has("speech.send")) { result = "rejected"; reason = "send-unsupported"; }
                else
                {
                    try
                    {
                        var speech = MainSpeech();
                        if (speech == null) { result = "rejected"; reason = "speech-not-ready"; }
                        else
                        {
                            // Use the game's complete local path: filter, network send and my own cat's bubble.
                            string filterReason = "filter";
                            bool? blocked = null;
                            try { blocked = FilterBlocks(text, out filterReason); } catch (Exception fex) { Logger.LogWarning("filter check: " + fex.Message); }
                            // The game's own path is authoritative. The precheck only explains an observed refusal.
                            bool? entered;
                            if (_network != null) entered = _network.Invoke(text, () => _c.Call("speech.send", speech, text));
                            else { _c.Call("speech.send", speech, text); entered = null; }
                            if (entered == false) { result = blocked == true ? "filtered" : "rejected"; reason = blocked == true ? filterReason : "native-not-sent"; }
                            else if (entered == null) { result = "unconfirmed"; reason = "observer-unavailable"; }
                            try { Diag("app-send key=" + SpeechDiagnostics().Key(text) + " result=" + result + " reason=" + (reason ?? "none")); }
                            catch (Exception ex) { Diag("speech trace unavailable: " + ex.GetType().Name); }
                        }
                    }
                    catch (Exception ex) { result = "unconfirmed"; reason = "native-call-error"; Diag("native send failed: " + ex.GetType().Name); }
                }
                WriteSendResult(id, result, reason);
            }
        }

        private readonly RequestLedger _requests = new RequestLedger();
        private void WriteSendResult(string id, string result, string reason)
        {
            var r = Exchange.Header(Version);
            r["request_id"] = id; r["result"] = result; r["reason"] = reason; r["game_session"] = _gameSession;
            WriteAtomic(Path.Combine(Exchange.ResultsDir, id + ".json"), Json.Write(r));
        }

        /// <summary>
        /// Writes a whole file in one call. The game's stripped mscorlib has no File.Move/File.Replace, so this is not an
        /// atomic swap; the app treats an unreadable (half written) file as "not readable right now" and retries.
        /// </summary>
        private void WriteAtomic(string name, string text)
        {
            var path = Path.Combine(_dir, name);
            var bytes = new UTF8Encoding(false).GetBytes(text);
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)) { fs.Write(bytes, 0, bytes.Length); fs.Flush(); }
        }
    }
}
