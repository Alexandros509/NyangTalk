using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class BufferedExchangeWriterTests
    {
        private static byte[] Row(string s) { return new UTF8Encoding(false).GetBytes(s + "\n"); }
        private static void Until(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && timer.ElapsedMilliseconds < 5000) Thread.Sleep(2);
            A.True(condition(), "worker reached its checkpoint");
        }

        [Test("recording,integrity,bounded-memory")]
        public static void ABlockedDiskHasBoundedMemoryAndNeverBlocksTheGameCaller()
        {
            var dir = Ctx.NewDir("writer-bounds");
            using (var entered = new ManualResetEvent(false)) using (var release = new ManualResetEvent(false))
            using (var writer = new BufferedExchangeWriter(dir, (p, b) => { entered.Set(); release.WaitOne(10000); }, 8, 2))
            {
                try
                {
                    A.True(writer.Enqueue("lobby.ndjson", Row("aaaa")), "first row accepted");
                    A.True(entered.WaitOne(5000), "disk sink blocked on worker");
                    A.True(writer.Enqueue("lobby.ndjson", Row("b")), "second row accepted");
                    var timer = Stopwatch.StartNew();
                    for (int i = 0; i < 1000; i++) A.False(writer.Enqueue("lobby.ndjson", Row("c")), "overflow is explicit");
                    A.True(timer.ElapsedMilliseconds < 1000, "caller does not wait for the blocked disk");
                    var snapshot = writer.Snapshot();
                    A.Eq(2, snapshot.Pending, "in-flight rows also count against capacity");
                    A.Eq(7, snapshot.BufferedBytes, "bounded byte ownership includes in-flight batch");
                    A.Eq(1000L, snapshot.Rejected, "overflow is measurable, not silent");
                }
                finally { release.Set(); }
                A.True(writer.Complete(5000), "accepted rows drain");
                A.Eq(2L, writer.Snapshot().Written, "only accepted rows reported written");
            }
        }

        [Test("recording,integrity")]
        public static void WritesKeepTheirRoomOrderAndCopyCallerOwnedBuffers()
        {
            var dir = Ctx.NewDir("writer-order"); int caller = Thread.CurrentThread.ManagedThreadId, worker = caller;
            var output = new List<string>();
            using (var entered = new ManualResetEvent(false)) using (var release = new ManualResetEvent(false))
            using (var writer = new BufferedExchangeWriter(dir, (p, b) =>
            {
                worker = Thread.CurrentThread.ManagedThreadId; entered.Set(); release.WaitOne(10000);
                output.Add(Path.GetFileName(p) + ":" + Encoding.UTF8.GetString(b));
            }))
            {
                var row = Row("one");
                try
                {
                    writer.Enqueue("room-a.ndjson", row); A.True(entered.WaitOne(5000), "worker started"); row[0] = (byte)'X';
                    writer.Enqueue("room-b.ndjson", Row("two")); writer.Enqueue("room-a.ndjson", Row("three"));
                }
                finally { release.Set(); }
                A.True(writer.Complete(5000), "drained");
                A.True(worker != caller, "disk sink is never the game thread");
                A.True(output.SequenceEqual(new[] { "room-a.ndjson:one\n", "room-b.ndjson:two\n", "room-a.ndjson:three\n" }), "queued room snapshots and bytes remain exact");
            }
        }

        [Test("recording,integrity")]
        public static void ATransientSharingFailureRetainsRowsUntilTheyCanBeWritten()
        {
            var dir = Ctx.NewDir("writer-retry"); var path = Path.Combine(dir, "lobby.ndjson");
            File.WriteAllText(path, "", new UTF8Encoding(false));
            using (var writer = new BufferedExchangeWriter(dir))
            {
                using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    for (int i = 0; i < 8; i++) writer.Enqueue("lobby.ndjson", Row("same legitimate message"));
                    Until(() => writer.Snapshot().Error != null);
                    A.Eq(8, writer.Snapshot().Pending, "failed writes are not acknowledged or discarded");
                    A.Eq(0L, writer.Snapshot().Written, "not written yet");
                }
                A.True(writer.Complete(5000), "retry drains after the lock clears");
                A.Eq(8, File.ReadAllLines(path).Length, "each identical legitimate event survives exactly once");
                A.Eq(8L, writer.Snapshot().Written, "written count reflects completed file writes");
                A.Eq(0L, writer.Snapshot().Rejected, "no loss on a recoverable error");
                A.True(writer.Snapshot().Error == null, "recovery clears the fault");
            }
        }

        [Test("recording,retention,integrity")]
        public static void RetentionYieldsToIncomingMessagesAndDoesNotBlockShutdown()
        {
            var dir = Ctx.NewDir("writer-maintenance");
            using (var entered = new ManualResetEvent(false)) using (var writer = new BufferedExchangeWriter(dir))
            {
                int caller = Thread.CurrentThread.ManagedThreadId, maintenanceThread = caller;
                A.True(writer.ScheduleMaintenance(interrupted =>
                {
                    maintenanceThread = Thread.CurrentThread.ManagedThreadId; entered.Set();
                    while (!interrupted()) Thread.Sleep(1);
                    return false;
                }), "maintenance queued");
                A.True(entered.WaitOne(5000), "maintenance started");
                A.False(writer.ScheduleMaintenance(stop => true), "only one pending sweep");
                writer.Enqueue("lobby.ndjson", Row("live event"));
                Until(() => writer.Snapshot().Written == 1);
                A.True(maintenanceThread != caller, "maintenance never runs on game thread");
                A.True(writer.Complete(5000), "shutdown does not wait for maintenance retry");
                A.Eq("live event\n", File.ReadAllText(Path.Combine(dir, "lobby.ndjson")), "new chat is flushed first");
            }
        }

        [Test("recording,integrity")]
        public static void ShutdownReportsUnwrittenRowsIfTheDiskCannotRecover()
        {
            var dir = Ctx.NewDir("writer-permanent");
            using (var writer = new BufferedExchangeWriter(dir, (p, b) => { throw new IOException("fixture blocked"); }))
            {
                writer.Enqueue("lobby.ndjson", Row("one")); writer.Enqueue("lobby.ndjson", Row("two"));
                A.True(writer.Complete(5000), "failed disk cannot hold process shutdown forever");
                var result = writer.Snapshot();
                A.Eq(0L, result.Written, "no false success"); A.Eq(2L, result.Rejected, "all unwritten rows accounted for");
                A.True(result.Error != null, "failure remains visible after shutdown");
                A.Eq(0, result.BufferedBytes, "buffers released");
            }
        }

        [Test("recording,integrity")]
        public static void AMaintenanceFailureDoesNotStopNormalRecording()
        {
            var dir = Ctx.NewDir("writer-maintenance-fault");
            using (var writer = new BufferedExchangeWriter(dir))
            {
                writer.ScheduleMaintenance(stop => { throw new IOException("fixture maintenance failure"); });
                Until(() => writer.Snapshot().MaintenanceError != null);
                writer.Enqueue("lobby.ndjson", Row("new record"));
                A.True(writer.Complete(5000), "recording drains despite failed optional cleanup");
                A.Eq(1L, writer.Snapshot().Written, "new message written"); A.True(writer.Snapshot().Error == null, "recording is healthy");
            }
        }
    }
}
