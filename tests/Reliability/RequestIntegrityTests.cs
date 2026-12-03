using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class RequestIntegrityTests
    {
        private static byte[] Request(byte[] key, string id, string game = "generation-1")
        { return Encoding.UTF8.GetBytes(Json.Write(Exchange.MakeRequest(key, id, "12", "START,\"휴식\"", Fake.T0, game))); }
        [Test("R03,integrity")]
        public static void ExecutionRequiresTheCurrentGenerationAndAUniqueMatchingId()
        {
            var key = Exchange.NewKey(); var id = Guid.NewGuid().ToString("N"); var raw = Request(key, id); var ledger = new RequestLedger(); Dictionary<string, object> req;
            A.Eq(Exchange.RequestCheck.WrongGame, Exchange.VerifyForGame(raw, key, Fake.T0, "generation-2", "12", id, ledger, out req), "old game rejected");
            A.Eq(Exchange.RequestCheck.WrongLobby, Exchange.VerifyForGame(raw, key, Fake.T0, "generation-1", "13", id, ledger, out req), "old lobby rejected");
            A.Eq(Exchange.RequestCheck.Malformed, Exchange.VerifyForGame(raw, key, Fake.T0, "generation-1", "12", Guid.NewGuid().ToString("N"), ledger, out req), "renamed request rejected");
            A.Eq(Exchange.RequestCheck.Ok, Exchange.VerifyForGame(raw, key, Fake.T0, "generation-1", "12", id, ledger, out req), "first execution reserved");
            A.Eq(Exchange.RequestCheck.Duplicate, Exchange.VerifyForGame(raw, key, Fake.T0.AddSeconds(1), "generation-1", "12", id, ledger, out req), "same signed command never executes twice");
            A.Eq(Exchange.RequestCheck.Expired, Exchange.VerifyForGame(raw, key, Fake.T0.AddSeconds(31), "generation-1", "12", id, ledger, out req), "expired entries cannot execute after pruning");
        }
        [Test("R03,integrity")]
        public static void SignedContextCannotBeChangedAndLegacyRequestsNeverExecute()
        {
            var key = Exchange.NewKey(); var id = Guid.NewGuid().ToString("N"); var raw = Request(key, id); Dictionary<string, object> req;
            var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(raw).Replace("generation-1", "generation-2"));
            A.Eq(Exchange.RequestCheck.BadSession, Exchange.Verify(changed, key, Fake.T0, out req), "generation is authenticated");
            var old = Encoding.UTF8.GetBytes(Json.Write(Exchange.MakeRequest(key, id, "12", "legacy", Fake.T0)));
            A.Eq(Exchange.RequestCheck.WrongSchema, Exchange.VerifyForGame(old, key, Fake.T0, "generation-1", "12", id, new RequestLedger(), out req), "migration fails closed");
            var future = Encoding.UTF8.GetBytes(Json.Write(Exchange.MakeRequest(key, id, "12", "future", Fake.T0.AddHours(1), "generation-1")));
            A.Eq(Exchange.RequestCheck.Expired, Exchange.VerifyForGame(future, key, Fake.T0, "generation-1", "12", id, new RequestLedger(), out req), "future command refused");
        }
        [Test("R03,R07,integrity")]
        public static void AFullLedgerDoesNotForgetStillValidCommands()
        {
            var ledger = new RequestLedger(); var first = Guid.NewGuid().ToString("N");
            A.Eq(Exchange.RequestCheck.Ok, ledger.Reserve(first, Fake.T0.AddSeconds(30), Fake.T0), "first");
            for (int i = 1; i < RequestLedger.Capacity; i++) A.Eq(Exchange.RequestCheck.Ok, ledger.Reserve(Guid.NewGuid().ToString("N"), Fake.T0.AddSeconds(30), Fake.T0), "bounded reserve");
            A.Eq(Exchange.RequestCheck.Busy, ledger.Reserve(Guid.NewGuid().ToString("N"), Fake.T0.AddSeconds(30), Fake.T0), "overflow is explicit");
            A.Eq(Exchange.RequestCheck.Duplicate, ledger.Reserve(first, Fake.T0.AddSeconds(30), Fake.T0), "old valid ID retained");
            A.Eq(Exchange.RequestCheck.Ok, ledger.Reserve(Guid.NewGuid().ToString("N"), Fake.T0.AddSeconds(60), Fake.T0.AddSeconds(31)), "expired entries reclaimed");
        }
        [Test("R03,R07,integrity")]
        public static void JsonRejectsAmbiguousKeysAndExcessiveNesting()
        {
            object value; A.False(Json.TryParse("{\"id\":1,\"id\":2}", out value), "duplicate key");
            A.False(Json.TryParse(new string('[', 1000) + "0" + new string(']', 1000), out value), "bounded nesting");
            A.True(Json.TryParse("{\"text\":\"START,\\\"휴식\\\"\"}", out value), "punctuation and Korean remain literal text");
        }
    }
}
