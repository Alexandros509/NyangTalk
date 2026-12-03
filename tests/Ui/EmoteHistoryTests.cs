using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using NyangTalk.Adapters.Storage;
using NyangTalk.App.Rendering;
using NyangTalk.Application;

namespace NyangTalk.Tests
{
    public static class EmoteHistoryTests
    {
        private static string Picture(string root, string id)
        {
            var folder = Path.Combine(root, "exchange", "emotes"); Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, id + ".png");
            using (var bitmap = new Bitmap(48, 48)) { using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.Orange); bitmap.Save(path, ImageFormat.Png); }
            return path;
        }

        [Test("50-2,history,emote-history")]
        public static void OldArchivedEmotesRenderTheirExistingImagesAfterRestartWithoutLiveMetadata()
        {
            var root = Ctx.NewDir("emote-history-restart");
            var first = Picture(root, "491"); var second = Picture(root, "502");
            var messages = Enumerable.Range(0, 11).Select(i => Fake.Emote("other", "491", i))
                .Concat(Enumerable.Range(20, 9).Select(i => Fake.Emote("other", "502", i))).ToList();
            new FileHistoryStore(Path.Combine(root, "history")).Append("old-room", "saved", messages);
            for (int start = 0; start < 2; start++)
            using (var rig = new UiRig("emote-history-restart", 0, root))
            {
                A.Eq(0, rig.Host.Chat.Status.Emotes.Count, "new game has no current emote catalogue");
                rig.Host.Chat.OpenArchived("old-room", "saved"); rig.Form.RefreshChat();
                var rows = rig.Form.Chat.Rows.Where(r => r.Kind == RowKind.Emote).ToList();
                A.Eq(2, rows.Count, "both earlier emote groups remain");
                A.True(rows[0].Parts.Any(p => p.Kind == PartKind.Image && p.Text == first), "491 uses its old cached picture");
                A.True(rows[1].Parts.Any(p => p.Kind == PartKind.Image && p.Text == second), "502 uses its old cached picture");
                A.True(rows[0].Parts.Any(p => p.Text == "×11") && rows[1].Parts.Any(p => p.Text == "×9"), "group counts preserved");
            }
        }

        [Test("50-2,history,emote-history")]
        public static void EmoteNamesPersistAndMissingLiveEntriesCannotEraseCachedPictures()
        {
            var root = Ctx.NewDir("emote-history-names"); var file = Picture(root, "491");
            var docs = new JsonDocumentStore(Path.Combine(root, "data"));
            var catalogue = new EmoteCatalog(docs, Path.Combine(root, "exchange"));
            catalogue.Remember(new Dictionary<string, EmoteInfo> { { "491", new EmoteInfo { Name = "cached name", File = file } } });
            var restarted = new EmoteCatalog(docs, Path.Combine(root, "exchange"));
            restarted.Remember(new Dictionary<string, EmoteInfo> { { "491", new EmoteInfo { GivenUp = true } } });
            A.Eq("cached name", restarted.Find("491").Name, "name survives a new game and app");
            A.Eq(file, restarted.Find("491").File, "blank or failed live entry does not hide the existing image");
            A.Eq<EmoteInfo>(null, restarted.Find("../491"), "history ids cannot escape the image cache");
            File.Delete(file);
            A.Eq<string>(null, restarted.Find("491").File, "actually missing image falls back to text");
            A.Eq("cached name", restarted.Find("491").Name, "fallback uses the saved name");
            restarted.Clear();
            A.Eq<EmoteInfo>(null, new EmoteCatalog(docs, Path.Combine(root, "exchange")).Find("491"), "game-build invalidation clears stale names");
        }

        [Test("50-2,history,emote-history")]
        public static void EmoteMetadataWriteFailureKeepsImagesUsableAndDoesNotRetryOnEveryFrame()
        {
            var root = Ctx.NewDir("emote-history-write"); var file = Picture(root, "491");
            var catalogue = new EmoteCatalog(new JsonDocumentStore(Path.Combine(root, "data")), Path.Combine(root, "exchange"));
            int writes = 0, reports = 0; catalogue.Report = message => reports++;
            int retries = AtomicFile.Retries;
            try
            {
                AtomicFile.Retries = 0;
                AtomicFile.FailureInjector = path => { writes++; return new IOException("cache save failed"); };
                var live = new Dictionary<string, EmoteInfo> { { "491", new EmoteInfo { Name = "name" } } };
                catalogue.Remember(live); catalogue.Remember(live);
                A.Eq(1, writes, "failed optional metadata is not written repeatedly"); A.Eq(1, reports, "save failure is reported");
                A.Eq(file, catalogue.Find("491").File, "picture lookup still works");
            }
            finally { AtomicFile.FailureInjector = null; AtomicFile.Retries = retries; }
        }
    }
}
