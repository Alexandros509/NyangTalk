using System;
using System.IO;
using System.Linq;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class DiagnosticArchiveTests
    {
        [Test("diagnostics,bounded-memory")]
        public static void RestartKeepsABoundedTailOfThePreviousComponentRun()
        {
            var path = Path.Combine(Ctx.NewDir("diag-archive"), "component.log");
            var content = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
            File.WriteAllBytes(path, content); DiagnosticArchive.Reset(path, 256);
            A.Eq(0L, new FileInfo(path).Length, "new run gets a fresh log");
            A.True(File.ReadAllBytes(path + ".previous").SequenceEqual(content.Skip(content.Length - 256)), "bounded earlier evidence survives restart");
        }

        [Test("diagnostics,integrity")]
        public static void AFailedArchiveDoesNotEraseTheCurrentRun()
        {
            var path = Path.Combine(Ctx.NewDir("diag-archive-fail"), "component.log");
            File.WriteAllText(path, "earlier failure evidence");
            File.WriteAllText(path + ".previous", "older archive");
            using (var held = new FileStream(path + ".previous", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                A.Throws<IOException>(() => DiagnosticArchive.Reset(path, 256), "archive write blocked");
            A.Eq("earlier failure evidence", File.ReadAllText(path), "never clear the original before archiving succeeds");
        }
    }
}
