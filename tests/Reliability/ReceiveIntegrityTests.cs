using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NyangTalk.Adapters.GameExchange;
using NyangTalk.Adapters.Storage;
using NyangTalk.App.Demo;
using NyangTalk.Application;
using NyangTalk.Domain.Conversation;
using NyangTalk.Domain.GameLink;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class ReceiveIntegrityTests
    {
        private static string Line(string id, string lobby, int seconds)
        { return FakeGame.MessageLine(id, lobby, "1", "fixture", id, "text", null, Fake.T0.AddSeconds(seconds), false, null); }

        [Test("R01,integrity")]
        public static void DamagedRecordIsQuarantinedAndRepairReplaysOnceAcrossRestart()
        {
            var root = Ctx.NewDir("receive-repair"); var docs = new JsonDocumentStore(Path.Combine(root, "docs"));
            var exchange = new FileExchange(Path.Combine(root, "exchange"), docs); const string lobby = "12";
            var file = Path.Combine(exchange.Folder, Exchange.LobbyFile(lobby));
            File.WriteAllText(file, "{broken}\n" + Line("new", lobby, 10) + "\n");
            A.Eq(1, exchange.ReadNewMessages(lobby).Count, "valid line survives damage"); exchange.CommitRead(lobby);
            var quarantine = Directory.GetFiles(Path.Combine(exchange.Folder, "quarantine"), "*.json");
            A.Eq(1, quarantine.Length, "bad source preserved separately");
            var record = Json.Obj(Json.Parse(File.ReadAllText(quarantine[0])));
            A.Eq("{broken}", Encoding.UTF8.GetString(Convert.FromBase64String(Json.Str(record, "sample_base64"))), "exact original bytes retained");
            File.WriteAllText(file, Line("repaired", lobby, 0) + "\n" + Line("new", lobby, 10) + "\n");
            var got = exchange.ReadNewMessages(lobby); A.Eq("repaired", got.Single().Id, "older repaired row is not discarded by time"); exchange.CommitRead(lobby);
            exchange = new FileExchange(exchange.Folder, docs);
            A.Eq(0, exchange.ReadNewMessages(lobby).Count, "durable receipts survive restart");
        }

        [Test("R01,integrity")]
        public static void ValidJsonWithChangedMessageBytesIsQuarantinedByItsChecksum()
        {
            var root = Ctx.NewDir("record-checksum"); var exchange = new FileExchange(root, null); const string lobby = "12";
            var record = Json.Obj(Json.Parse(Line("checksum", lobby, 0)));
            record["record_sha256"] = Exchange.MessageChecksum(record);
            var good = Json.Write(record); record["body"] = "changed after write";
            File.WriteAllText(Path.Combine(root, Exchange.LobbyFile(lobby)), Json.Write(record) + "\n");
            A.Eq(0, exchange.ReadNewMessages(lobby).Count, "parseable corruption is not displayed"); exchange.CommitRead(lobby);
            A.Eq(1L, exchange.DamagedRecords, "corruption is observable");
            File.WriteAllText(Path.Combine(root, Exchange.LobbyFile(lobby)), good + "\n");
            A.Eq("checksum", exchange.ReadNewMessages(lobby).Single().Id, "a repaired original can be read later");
        }

        [Test("R01,R07,integrity")]
        public static void AuxiliaryFilesStayBoundedAndDamageCannotStarveLaterResults()
        {
            var root = Ctx.NewDir("bounded-control"); var exchange = new FileExchange(root, null);
            var results = Path.Combine(root, Exchange.ResultsDir);
            File.WriteAllText(Path.Combine(results, "bad.json"), "{broken");
            File.WriteAllText(Path.Combine(results, "huge.json"), new string('x', 200000));
            for (int i = 0; i < 300; i++) File.WriteAllText(Path.Combine(results, i + ".json"), "{\"request_id\":\"" + i + "\",\"result\":\"delivered\"}");
            var first = exchange.ReadResults(); A.True(first.Count <= FileExchange.MaxBatchLines, "result work bounded");
            var second = exchange.ReadResults(); A.Eq(300, first.Count + second.Count, "valid results behind corrupt data remain reachable");
            A.Eq(0, Directory.GetFiles(results, "*.json").Length, "damaged results quarantined rather than retried forever");
            exchange.ReadChestLog();
            File.WriteAllText(Path.Combine(root, Exchange.ChestLogFile), new string('x', FileExchange.MaxReadBytes * 2 + 11) + "\n{\"kind\":\"Cosmetic\",\"called\":true}\n");
            var rows = new List<ChestLogRow>(); for (int i = 0; i < 5; i++) rows.AddRange(exchange.ReadChestLog());
            A.Eq(1, rows.Count, "oversized chest log record cannot block later valid rows");
            var historyRoot = Ctx.NewDir("oversized-receipt"); var history = new FileHistoryStore(historyRoot); var message = Fake.Text("once", "fixture", 0);
            history.Append("L", "fixture", new[] { message });
            File.WriteAllText(Path.Combine(historyRoot, "L.ndjson.receipts", "checkpoint.json"), new string('x', 100000));
            A.Eq(0, history.AppendNew("L", "fixture", new[] { message }).Count, "oversized derived index rebuilds without duplicate data");
        }

        [Test("R01,R07,integrity")]
        public static void ReadsHaveByteAndRowLimitsAndRecoverAfterAnOversizedLine()
        {
            var root = Ctx.NewDir("bounded-receive"); var exchange = new FileExchange(root, null); const string lobby = "12";
            File.WriteAllText(Path.Combine(root, Exchange.LobbyFile(lobby)), new string('x', FileExchange.MaxReadBytes * 2 + 11) + "\n" +
                string.Join("\n", Enumerable.Range(0, 700).Select(i => Line("m" + i, lobby, i))) + "\n");
            var ids = new HashSet<string>();
            for (int i = 0; i < 20; i++)
            {
                var batch = exchange.ReadNewMessages(lobby);
                A.True(exchange.LastReadBytes <= FileExchange.MaxReadBytes, "bounded allocation"); A.True(batch.Count <= FileExchange.MaxBatchLines, "bounded work per batch");
                foreach (var m in batch) A.True(ids.Add(m.Id), "each valid row once"); exchange.CommitRead(lobby);
            }
            A.Eq(700, ids.Count, "all valid rows behind oversized input recovered");
            A.True(exchange.DamagedRecords > 0, "damage is observable");
        }

        [Test("R01,integrity")]
        public static void PartialLossIsDetectedEvenWhileMessagesContinueAndCanRecover()
        {
            var watch = new ReceiveWatch(); watch.Observe(Fake.T0, true, "s|L", 0, 0);
            bool warning = false;
            for (int i = 1; i <= 30; i++) warning |= watch.Observe(Fake.T0.AddSeconds(i), true, "s|L", i * 2, i);
            A.True(warning, "60 events and 30 arrivals no longer look healthy");
            A.False(watch.Observe(Fake.T0.AddSeconds(31), true, "s|L", 60, 60), "catch-up clears the warning");
            watch.Reset(); watch.Observe(Fake.T0, true, "s|L", 0, 0, 1);
            A.True(watch.Observe(Fake.T0.AddSeconds(21), true, "s|L", 1, 0, 1), "new sequence-aware peers detect one missing event");
        }

        [Test("R01,integrity")]
        public static void HistoryAppendRecoversAtEveryDurabilityBoundaryWithoutDuplicateMessages()
        {
            foreach (var stage in new[] { "prepared", "data", "index" })
            {
                var root = Ctx.NewDir("history-crash-" + stage); var history = new FileHistoryStore(root);
                var first = Fake.Text("a", "first", 0); var next = Fake.Text("b", "next", 1);
                history.Append("L", "fixture", new[] { first });
                try
                {
                    FileHistoryStore.AppendCheckpoint = value => { if (value == stage) throw new InvalidOperationException("terminated fixture"); };
                    A.Throws<InvalidOperationException>(() => history.Append("L", "fixture", new[] { next }), "interrupt at " + stage);
                }
                finally { FileHistoryStore.AppendCheckpoint = null; }
                history = new FileHistoryStore(root);
                var restored = history.LoadTail("L", 20);
                A.Eq(2, restored.Count, stage + ": complete records restored");
                A.Eq(0, history.AppendNew("L", "fixture", new[] { next }).Count, stage + ": replay is idempotent");
                A.Eq(2, history.ListRooms().Single().MessageCount, "index does not count replay twice");
            }
        }

        [Test("R01,integrity")]
        public static void IncompleteDurableAppendIsRepairedButForeignChangesAreKept()
        {
            var root = Ctx.NewDir("history-partial"); var history = new FileHistoryStore(root);
            var first = Fake.Text("a", "first", 0); var next = Fake.Text("b", "next", 1); history.Append("L", "fixture", new[] { first });
            try { FileHistoryStore.AppendCheckpoint = s => { if (s == "prepared") throw new InvalidOperationException(); }; A.Throws<InvalidOperationException>(() => history.Append("L", "fixture", new[] { next }), "prepare"); }
            finally { FileHistoryStore.AppendCheckpoint = null; }
            var file = Path.Combine(root, "L.ndjson");
            using (var stream = new FileStream(file, FileMode.Append)) { var b = Encoding.UTF8.GetBytes(FileHistoryStore.ToLine(next)); stream.Write(b, 0, 5); }
            A.Eq(2, new FileHistoryStore(root).LoadTail("L", 20).Count, "partial write repaired from journal");
            try { FileHistoryStore.AppendCheckpoint = s => { if (s == "prepared") throw new InvalidOperationException(); }; A.Throws<InvalidOperationException>(() => history.Append("L", "fixture", new[] { Fake.Text("c", "later", 2) }), "prepare next"); }
            finally { FileHistoryStore.AppendCheckpoint = null; }
            File.AppendAllText(file, "unrelated change\n"); var changed = File.ReadAllText(file);
            A.Throws<IOException>(() => new FileHistoryStore(root).LoadTail("L", 20), "unexpected bytes require recovery, not overwrite");
            A.Eq(changed, File.ReadAllText(file), "foreign bytes retained");
        }

        [Test("R01,R07,integrity")]
        public static void ReceiptCacheDamageAndOlderAppWritesRebuildFromAuthoritativeHistory()
        {
            var root = Ctx.NewDir("receipt-rebuild"); var history = new FileHistoryStore(root);
            var messages = Enumerable.Range(0, 500).Select(i => Fake.Text("a", "row " + i, i)).ToList(); history.Append("L", "fixture", messages);
            var folder = Path.Combine(root, "L.ndjson.receipts");
            foreach (var file in Directory.GetFiles(folder, "*.ids")) File.WriteAllText(file, "damaged-index\n");
            A.Eq(0, history.AppendNew("L", "fixture", messages).Count, "checksum mismatch rebuilds instead of accepting duplicates");
            var metadata = Json.Obj(Json.Parse(File.ReadAllText(Path.Combine(folder, "checkpoint.json")))); metadata["buckets"] = new Dictionary<string, object>();
            File.WriteAllText(Path.Combine(folder, "checkpoint.json"), Json.Write(metadata));
            A.Eq(0, history.AppendNew("L", "fixture", messages).Count, "missing index entries cannot masquerade as no receipts");
            var legacy = Fake.Text("legacy", "written by older app", 600);
            File.AppendAllText(Path.Combine(root, "L.ndjson"), FileHistoryStore.ToLine(legacy) + "\n");
            A.Eq(0, history.AppendNew("L", "fixture", new[] { legacy }).Count, "a write by an older app invalidates the derived index");
            A.Eq(501, File.ReadLines(Path.Combine(root, "L.ndjson")).Count(), "no duplicate durable records");
        }

        [Test("R01,integrity")]
        public static void StartupFinishesPendingHistoryEvenWithoutAnActiveGame()
        {
            var root = Ctx.NewDir("startup-recovery"); var history = new FileHistoryStore(root);
            try { FileHistoryStore.AppendCheckpoint = s => { if (s == "data") throw new InvalidOperationException(); }; A.Throws<InvalidOperationException>(() => history.Append("L", "offline fixture", new[] { Fake.Text("a", "durable", 0) }), "terminate after data"); }
            finally { FileHistoryStore.AppendCheckpoint = null; }
            history = new FileHistoryStore(root);
            A.Eq(1, history.ListRooms().Single().MessageCount, "startup recovery updates the room index");
            A.False(File.Exists(Path.Combine(root, "L.ndjson.pending.json")), "recovery is complete");
        }
    }
}
