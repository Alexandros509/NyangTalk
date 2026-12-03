using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NyangTalk.Adapters.Storage;
using NyangTalk.Application;
using NyangTalk.Shared;

namespace NyangTalk.Adapters.GameExchange
{
    public sealed partial class FileExchange : ILobbyExchange
    {
        private readonly Queue<Dictionary<string, object>> _lobbyQueue = new Queue<Dictionary<string, object>>();
        private readonly List<LobbyResult> _lobbyWriteResults = new List<LobbyResult>();
        public void WriteLobbyRequest(LobbyRequest request)
        {
            var value = LobbyWire.Request(request.Id, request.Action, request.GameSession, request.ExpectedLobby, request.Code, request.TargetId, request.ResolutionId, request.CreatedUtc, _key);
            if (BackgroundWrites)
            {
                lock (_writeGate) { if (_lobbyQueue.Count >= 16) throw new IOException("lobby queue full"); _lobbyQueue.Enqueue(value); }
            }
            else AtomicFile.WriteAllText(Path.Combine(_dir, LobbyWire.Requests, request.Id + ".json"), Json.Write(value));
        }
        private void DrainLobbyWrites(CancellationToken cancel)
        {
            for (int i = 0; i < 4; i++)
            {
                Dictionary<string, object> value;
                lock (_writeGate) { if (_lobbyQueue.Count == 0) return; value = _lobbyQueue.Dequeue(); }
                cancel.ThrowIfCancellationRequested();
                string reason = null, id = Json.Str(value, "request_id"), game = Json.Str(value, "game_session");
                try
                {
                    var status = ReadStatus(); DateTime expires;
                    reason = status == null || status.GameSession != game ? "game-changed"
                        : (status.Lobby == null ? null : status.Lobby.LobbyId) != Json.Str(value, "expected_lobby") ? "room-changed"
                        : !Exchange.TryIso(Json.Str(value, "expires_utc"), out expires) || UtcNow() > expires ? "expired"
                        : status.LobbyCommandVersion < LobbyWire.Version ? "component-update" : null;
                    if (reason == null) { AtomicFile.WriteAllText(Path.Combine(_dir, LobbyWire.Requests, id + ".json"), Json.Write(value)); continue; }
                    lock (_writeGate) _lobbyWriteResults.Add(new LobbyResult { Id = id, GameSession = game, Result = "failed", Reason = reason });
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    lock (_writeGate) _lobbyWriteResults.Add(new LobbyResult { Id = id, GameSession = game, Result = "unknown", Reason = "write-failed" });
                }
            }
        }
        public List<LobbyResult> ReadLobbyResults()
        {
            var results = new List<LobbyResult>();
            lock (_writeGate) { results.AddRange(_lobbyWriteResults); _lobbyWriteResults.Clear(); }
            foreach (var file in Directory.EnumerateFiles(Path.Combine(_dir, LobbyWire.Results), "*.json").Take(MaxBatchLines))
            {
                byte[] bytes;
                try { if (!ExchangeFiles.TryReadAllBytes(file, out bytes)) continue; }
                catch (InvalidDataException) { File.Delete(file); DamagedRecords++; continue; }
                catch (IOException) { continue; }
                object value = null;
                try { Json.TryParse(new UTF8Encoding(false, true).GetString(bytes), out value); } catch (DecoderFallbackException) { }
                var d = Json.Obj(value); string id = Json.Str(d, "request_id");
                if (d == null || !Exchange.IsRequestId(id) || id != Path.GetFileNameWithoutExtension(file))
                { Quarantine(Path.GetFileName(file), 0, bytes, 0, bytes.Length, "invalid-lobby-result"); File.Delete(file); continue; }
                results.Add(new LobbyResult { Id = id, Result = Json.Str(d, "result"), Reason = Json.Str(d, "reason"), GameSession = Json.Str(d, "game_session"), TargetId = Json.Str(d, "target_id"), TargetName = Json.Str(d, "target_name") });
                File.Delete(file);
            }
            return results;
        }
    }
}
