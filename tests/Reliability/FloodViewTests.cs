using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyangTalk.Adapters.Storage;
using NyangTalk.Application;
using NyangTalk.Domain.Conversation;

namespace NyangTalk.Tests
{
    public static class FloodViewTests
    {
        private static List<MeowGroupItem> Groups(IList<ChatMessage> messages)
        { return TimelineBuilder.Build(messages, new TimelineOptions()).OfType<MeowGroupItem>().ToList(); }
        private static string Hash(string path)
        { using (var s = File.OpenRead(path)) using (var h = SHA256.Create()) return Convert.ToBase64String(h.ComputeHash(s)); }

        [Test("flood,meow,integrity")]
        public static void HundredThousandMeowsKeepExactCountsInTwoDisplayRecords()
        {
            var compact = new MeowAccumulator();
            ChatMessage first = null;
            for (int i = 0; i < 100000; i++)
            {
                var m = Fake.Text(i % 2 == 0 ? "A" : "B", "야옹 야옹", i * .001);
                if (first == null) first = m;
                A.True(compact.Add(m), "within the display budget");
            }
            A.Eq(2, compact.Messages.Count, "two people retained, not 100,000 raw objects");
            var g = Groups(compact.Ordered()).Single();
            A.Eq(100000, g.TotalCount, "every event counted");
            A.True(g.TopPeople().All(p => p.Count == 50000), "per-person counts exact");
            A.Eq(Fake.T0, g.FirstUtc, "first time exact");
            A.Eq(Fake.T0.AddSeconds(99.999), g.LastUtc, "last time exact");
            A.Eq(1, first.Occurrences, "original event is never mutated");
        }

        [Test("flood,meow,integrity")]
        public static void ForwardAndReverseCompactionPreserveGroupBoundariesAndLegitimateRepeats()
        {
            var input = new[] { Fake.Text("A", "야옹 야옹", 0), Fake.Text("B", "Meow Meow", 180),
                Fake.Text("A", "야옹 야옹", 360), Fake.Text("A", "same", 361), Fake.Text("A", "same", 362),
                Fake.Text("A", "야옹 야옹", 363), Fake.Emote("B", "1", 364), Fake.Text("A", "야옹 야옹", 365),
                Fake.Text("A", "야옹 야옹", 546) };
            var forward = new MeowAccumulator(); var reverse = new MeowAccumulator(true);
            foreach (var m in input) forward.Add(m);
            foreach (var m in input.Reverse()) reverse.Add(m);
            foreach (var c in new[] { forward, reverse })
            {
                var g = Groups(c.Ordered());
                A.True(g.Select(x => x.TotalCount).SequenceEqual(new[] { 3, 1, 1, 1 }), "text, emote and >180s split groups");
                A.Eq(2, c.Messages.Count(m => m.Body == "same"), "legitimate identical text is not suppressed");
                A.Eq(Fake.T0.AddSeconds(360), g[0].LastUtc, "weighted group span retained");
            }
        }

        [Test("flood,history,integrity")]
        public static void FloodedHistoryTailRollsUpWithoutChangingOneByteOnDisk()
        {
            var dir = Ctx.NewDir("flood-history"); var file = Path.Combine(dir, "L.ndjson");
            using (var writer = new StreamWriter(file, false, new UTF8Encoding(false)))
            {
                writer.WriteLine(FileHistoryStore.ToLine(Fake.Text("A", "before", 0)));
                for (int i = 0; i < 20000; i++) writer.WriteLine(FileHistoryStore.ToLine(Fake.Text(i % 2 == 0 ? "A" : "B", "야옹 야옹", 1 + i * .001)));
            }
            var hash = Hash(file); var store = new FileHistoryStore(dir);
            var tail = store.LoadTail("L", 301);
            A.Eq(3, tail.Count, "one ordinary row plus two meow display records");
            A.Eq(20000, Groups(tail).Single().TotalCount, "all meows preserved");
            A.False(store.LastReadLimited, "compaction alone is not truncation");
            A.Eq(hash, Hash(file), "raw file not rewritten");
            A.Throws<InvalidDataException>(() => FileHistoryStore.ToLine(tail.First(m => m.Occurrences > 1)), "view rollups must never overwrite raw events");
        }

        [Test("flood,history,bounded-memory")]
        public static void OversizedLineAcrossBlocksIsSkippedWithoutHidingEarlierRecords()
        {
            var dir = Ctx.NewDir("flood-long-line"); var file = Path.Combine(dir, "L.ndjson");
            File.WriteAllText(file, FileHistoryStore.ToLine(Fake.Text("A", "older", 0)) + "\n", new UTF8Encoding(false));
            using (var stream = new FileStream(file, FileMode.Append))
            { var block = Enumerable.Repeat((byte)'x', 65536).ToArray(); for (int i = 0; i < 64; i++) stream.Write(block, 0, block.Length); stream.WriteByte(10); }
            File.AppendAllText(file, FileHistoryStore.ToLine(Fake.Text("A", "newer", 1)) + "\n", new UTF8Encoding(false));
            var store = new FileHistoryStore(dir); var tail = store.LoadTail("L", 301);
            A.True(tail.Select(m => m.Body).SequenceEqual(new[] { "older", "newer" }), "both complete ordinary records survive a giant line");
            A.True(store.LastReadLimited, "skipped oversize is explicit");
        }

        [Test("flood,history,bounded-memory")]
        public static void DisplayEntryAndCharacterLimitsAreExplicit()
        {
            var entries = new MeowAccumulator();
            for (int i = 0; i < MeowAccumulator.MaxEntries; i++) A.True(entries.Add(Fake.Text("A", "야옹 야옹", i * 181)), "separate groups fit");
            A.False(entries.Add(Fake.Text("A", "야옹 야옹", MeowAccumulator.MaxEntries * 181)), "next group refused");
            A.True(entries.Limited, "entry limit visible");
            var chars = new MeowAccumulator(); var text = new string('z', 100000);
            for (int i = 0; i < 100 && !chars.Limited; i++) chars.Add(Fake.Text("A", text, i));
            A.True(chars.Limited && chars.Messages.Count < 50, "large text cannot bypass memory budget");
        }

        [Test("flood,history,notice")]
        public static void HistoryLimitReachesPreparedPollNotice()
        {
            var r = new Rig("flood-notice"); r.GameTick();
            File.WriteAllText(Path.Combine(r.Dir, "history", r.Game.LobbyId + ".ndjson"), new string('x', 200000) + "\n");
            var prepared = r.Chat.PreparePoll(r.Chat.CapturePoll());
            A.True(prepared.Notices.Contains("history.viewLimited"), "worker sends the visible limitation to UI");
        }

        [Test("flood,history,order")]
        public static void EqualTimestampsKeepFileOrderAndTheFirstMeowGroupKey()
        {
            var dir = Ctx.NewDir("flood-same-time"); var file = Path.Combine(dir, "L.ndjson");
            var input = new[] { Fake.Text("A", "first", 0), Fake.Text("B", "second", 0),
                Fake.Text("A", "야옹 야옹", 0), Fake.Text("A", "야옹 야옹", 0), Fake.Text("B", "last", 0) };
            File.WriteAllLines(file, input.Select(FileHistoryStore.ToLine), new UTF8Encoding(false));
            var tail = new FileHistoryStore(dir).LoadTail("L", 301);
            A.True(tail.Select(m => m.Body).SequenceEqual(new[] { "first", "second", "야옹 야옹", "last" }), "same-time records retain disk order");
            A.Eq(input[2].Id, Groups(tail).Single().Members[0].Id, "group anchor is the earliest raw record");
        }

        [Test("flood,meow,live-replay")]
        public static void LivePollingAndReloadKeepExactTotalsAndAllRawRows()
        {
            var r = new Rig("flood-live"); r.Step();
            for (int batch = 0; batch < 6; batch++)
            {
                for (int i = 0; i < 80; i++) r.Game.Say(1 + i % 2, "야옹 야옹", r.Clock.Now.AddMilliseconds(i));
                r.Chat.ApplyPrepared(r.Chat.PreparePoll(r.Chat.CapturePoll()));
            }
            A.Eq(480, Groups(r.Chat.Messages).Single().TotalCount, "live totals exact");
            A.Eq(2, r.Chat.Messages.Count, "live view remains compact");
            var file = Path.Combine(r.Dir, "history", r.Game.LobbyId + ".ndjson");
            A.Eq(480, File.ReadLines(file).Count(), "every original ID persists");
            var restarted = new ChatService(r.Exchange, r.History, r.Clock, new EventBus(), r.Prefs, r.Docs);
            restarted.Poll(); restarted.Poll();
            A.Eq(480, Groups(restarted.Messages).Single().TotalCount, "restart and repeated poll do not recount stored data");
            A.Eq(480, File.ReadLines(file).Count(), "no replay duplication");
        }
    }
}
