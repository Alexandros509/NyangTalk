using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyangTalk.Shared
{
    /// <summary>Separate authenticated commands; chat text can never become a lobby operation.</summary>
    public static class LobbyWire
    {
        public const int Version = 1;
        public const string Requests = "lobby-commands", Results = "lobby-results";
        private static string Canonical(IDictionary<string, object> value)
        {
            var b = new StringBuilder("NyangTalk/lobby/1:");
            foreach (var key in new[] { "request_id", "action", "game_session", "expected_lobby", "code", "target_id", "resolution_id", "created_utc", "expires_utc" })
            { object v; value.TryGetValue(key, out v); var s = Json.Write(v); b.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s); }
            return b.ToString();
        }
        public static Dictionary<string, object> Request(string id, string action, string game, string expected, string code, string target, string resolution, DateTime now, byte[] key)
        {
            var d = Exchange.Header(Exchange.ComponentVersion);
            d["lobby_command_version"] = (long)Version; d["request_id"] = id; d["action"] = action; d["game_session"] = game;
            d["expected_lobby"] = expected; d["code"] = code; d["target_id"] = target; d["resolution_id"] = resolution;
            d["created_utc"] = Exchange.Iso(now); d["expires_utc"] = Exchange.Iso(now + Exchange.RequestLifetime);
            d["session"] = Exchange.Sign(key, Canonical(d)); return d;
        }
        public static string Verify(byte[] raw, byte[] key, string fileId, string game, string current, DateTime now, RequestLedger ledger, out Dictionary<string, object> request)
        {
            request = null;
            if (raw == null || raw.Length > Exchange.MaxRequestBytes) return "invalid";
            object value;
            try { if (!Json.TryParse(new UTF8Encoding(false, true).GetString(raw), out value)) return "invalid"; }
            catch (DecoderFallbackException) { return "invalid"; }
            var d = Json.Obj(value); if (d == null || key == null || key.Length < 16) return "invalid";
            var signature = Json.Str(d, "session") ?? ""; var expected = Exchange.Sign(key, Canonical(d));
            if (signature.Length != expected.Length) return "invalid";
            int difference = 0; for (int i = 0; i < signature.Length; i++) difference |= signature[i] ^ expected[i];
            if (difference != 0) return "invalid";
            var id = Json.Str(d, "request_id");
            if (!Exchange.IsRequestId(id) || id != fileId || Json.Long(d, "lobby_command_version", 0) != Version) return "invalid";
            request = d;
            if (ledger.Seen(id, now)) return "duplicate";
            if (string.IsNullOrEmpty(game) || Json.Str(d, "game_session") != game) return "game-changed";
            if (Json.Str(d, "expected_lobby") != current) return "room-changed";
            DateTime created, expires;
            if (!Exchange.TryIso(Json.Str(d, "created_utc"), out created) || !Exchange.TryIso(Json.Str(d, "expires_utc"), out expires)
                || created > now.AddSeconds(5) || created < now - Exchange.RequestLifetime || expires < now || expires < created || expires > created + Exchange.RequestLifetime) return "expired";
            var action = Json.Str(d, "action");
            if (action != "resolve" && action != "join" && action != "leave") return "invalid";
            if (action == "resolve" && !ValidCode(Json.Str(d, "code"))) return "invalid-code";
            ulong target;
            if (action == "join" && (!ulong.TryParse(Json.Str(d, "target_id"), NumberStyles.None, CultureInfo.InvariantCulture, out target) || target == 0 || !Exchange.IsRequestId(Json.Str(d, "resolution_id")))) return "invalid";
            var reserved = ledger.Reserve(id, expires, now);
            return reserved == Exchange.RequestCheck.Ok ? null : reserved == Exchange.RequestCheck.Duplicate ? "duplicate" : "busy";
        }
        public static bool ValidCode(string code)
        {
            if (code == null || code.Length < 5 || code.Length > 12 || code != code.Trim()) return false;
            foreach (char c in code) if (char.IsControl(c) || char.IsWhiteSpace(c)) return false;
            return true;
        }
    }
}
