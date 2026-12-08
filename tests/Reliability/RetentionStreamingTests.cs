using System;
using System.IO;
using System.Linq;
using System.Text;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class RetentionStreamingTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        private static byte[] Bytes(string s) { return new UTF8Encoding(false).GetBytes(s); }
        private static string Old { get { return "{\"time_utc\":\"2020-01-01T00:00:00Z\"}\n"; } }
        private static string Recent { get { return "{\"time_utc\":\"2026-12-09T00:00:00Z\",\"body\":\"같은 글 🐈\"}\r\n"; } }

        [Test("retention,integrity,bounded-memory")]
        public static void RetentionPreservesUnknownMalformedOversizedAndPartialBytesExactly()
        {
            var path = Path.Combine(Ctx.NewDir("retention-bytes"), "lobby.ndjson");
            var oversized = Enumerable.Repeat((byte)'x', ExchangeRetention.MaxLineBytes + 19).Concat(new byte[] { 10 }).ToArray();
            var unknown = new byte[] { 255, 254, 10 };
            var suffix = Bytes("{\"still writing\":");
            var expected = Bytes(Recent + Recent).Concat(unknown).Concat(oversized).Concat(suffix).ToArray();
            File.WriteAllBytes(path, Bytes(Recent + Recent + Old).Concat(unknown).Concat(oversized).Concat(suffix).ToArray());
            A.Eq(1, ExchangeRetention.TrimFile(path, Now, 30), "only an expired complete record is removed");
            A.True(File.ReadAllBytes(path).SequenceEqual(expected), "kept bytes and legitimate repeated messages are exact");
        }

        [Test("retention,integrity")]
        public static void CancellationLeavesTheOriginalAndRemovesItsTemporaryFile()
        {
            var dir = Ctx.NewDir("retention-cancel"); var path = Path.Combine(dir, "lobby.ndjson");
            var original = Bytes(Recent + Old + Recent);
            File.WriteAllBytes(path, original); int calls = 0;
            A.Eq(0, ExchangeRetention.TrimFile(path, Now, 30, () => ++calls > 1), "a cancelled pass commits no removals");
            A.True(File.ReadAllBytes(path).SequenceEqual(original), "original unchanged");
            A.Eq(1, Directory.GetFiles(dir).Length, "temporary is gone");
        }

        [Test("retention,integrity")]
        public static void ReplacementFailureNeverTruncatesTheOriginal()
        {
            var dir = Ctx.NewDir("retention-replace-fail"); var path = Path.Combine(dir, "lobby.ndjson");
            var original = Bytes(Old + Recent); File.WriteAllBytes(path, original);
            using (var denyReplace = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                A.Throws<IOException>(() => ExchangeRetention.TrimFile(path, Now, 30), "replacement is blocked by a reader without delete sharing");
            A.True(File.ReadAllBytes(path).SequenceEqual(original), "no in-place truncation");
            A.Eq(1, Directory.GetFiles(dir).Length, "failed output cleaned up");
        }

        [Test("retention,integrity")]
        public static void TheSnapshotRejectsConcurrentAppendsUntilItIsReleased()
        {
            var path = Path.Combine(Ctx.NewDir("retention-sharing"), "lobby.ndjson");
            File.WriteAllText(path, Old + Recent); bool checkedOnce = false;
            ExchangeRetention.TrimFile(path, Now, 30, () =>
            {
                if (!checkedOnce)
                {
                    checkedOnce = true;
                    A.Throws<IOException>(() => { using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { } }, "snapshot cannot lose an append at replacement");
                }
                return true;
            });
            A.True(checkedOnce, "snapshot inspected");
            using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { }
        }

        [Test("retention,integrity")]
        public static void RewritingAcrossManyBufferBoundariesPreservesTheExactKeptPrefix()
        {
            var path = Path.Combine(Ctx.NewDir("retention-prefix-boundary"), "lobby.ndjson");
            var prefix = string.Concat(Enumerable.Repeat(Recent, 3000));
            var suffix = Recent + "{\"unfinished\":";
            File.WriteAllBytes(path, Bytes(prefix + Old + suffix));
            A.Eq(1, ExchangeRetention.TrimFile(path, Now, 30), "expired row after a multi-buffer prefix");
            A.True(File.ReadAllBytes(path).SequenceEqual(Bytes(prefix + suffix)), "prefix copy does not overwrite the currently scanned input buffer");
        }

        [Test("retention,bounded-memory")]
        public static void A64MegabyteUnterminatedLineDoesNotRequireFileSizedMemory()
        {
            var path = Path.Combine(Ctx.NewDir("retention-large-line"), "lobby.ndjson");
            var block = Enumerable.Repeat((byte)'x', 64 * 1024).ToArray();
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                for (int i = 0; i < 1024; i++) file.Write(block, 0, block.Length);
            long start = GC.GetTotalMemory(true), maximum = start;
            A.Eq(0, ExchangeRetention.TrimFile(path, Now, 30, () => { maximum = Math.Max(maximum, GC.GetTotalMemory(false)); return false; }), "an incomplete oversized record is kept");
            A.True(maximum - start < 16L * 1024 * 1024, "memory stays below a fraction of the source size");
            A.Eq(64L * 1024 * 1024, new FileInfo(path).Length, "all original bytes kept");
            Ctx.Measurements.Add("64 MiB retention fixture peak managed growth: " + (maximum - start) + " bytes");
        }
    }
}
