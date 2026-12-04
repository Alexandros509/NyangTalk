using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using NyangTalk.Adapters.Metadata;
using NyangTalk.Adapters.Storage;
using NyangTalk.App;
using NyangTalk.App.Rendering;
using NyangTalk.Application;
using NyangTalk.Domain.GameLink;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    /// <summary>0.1.15: a game change keeps emote and cat pictures; an older connector is named as the chest blocker.</summary>
    public static class GameChangeKeepTests
    {
        private static string Picture(string folder, string name)
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            using (var bitmap = new Bitmap(48, 48)) { using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.Orange); bitmap.Save(path, ImageFormat.Png); }
            return path;
        }

        /// <summary>Runs the app's result handling for a finished game check, as after a detected game update.</summary>
        private static void GameChanged(CheckReport report)
        {
            var apply = typeof(LinkServices).GetMethod("ApplyCheck", BindingFlags.Instance | BindingFlags.NonPublic);
            if (apply == null) throw new AssertFailed("ApplyCheck not found");
            apply.Invoke(Shell.Link, new object[] { report, true, null, (bool?)false, null });
        }

        [Test("50-2,70-2.2,0.1.15-그림유지")]
        public static void GameChangeKeepsEmotePicturesNamesAndCatPictures()
        {
            var root = Ctx.NewDir("game-change-keep");
            var emotes = Path.Combine(root, "exchange", Exchange.EmoteDir);
            var first = Picture(emotes, "491.png"); var second = Picture(emotes, "502.png");
            var cat = Picture(Path.Combine(root, "exchange", Exchange.PortraitDir), "76561190000000002.png");
            var messages = Enumerable.Range(0, 3).Select(i => Fake.Emote("other", "491", i))
                .Concat(Enumerable.Range(10, 2).Select(i => Fake.Emote("other", "502", i))).ToList();
            new FileHistoryStore(Path.Combine(root, "history")).Append("old-room", "saved", messages);
            using (var rig = new UiRig("game-change-keep", 0, root))
            {
                rig.Host.Emotes.Remember(new Dictionary<string, EmoteInfo>
                {
                    { "491", new EmoteInfo { Name = "wave", File = first } }, { "502", new EmoteInfo { Name = "sleep", File = second } }
                });
                GameChanged(new CheckReport());
                A.True(File.Exists(first) && File.Exists(second), "emote pictures survive the game change");
                A.True(File.Exists(cat), "cat pictures survive the game change");
                A.Eq("wave", rig.Host.Emotes.Find("491").Name, "emote names survive the game change");
                A.Eq(first, rig.Host.Emotes.Find("491").File, "the kept picture is still found");
                rig.Host.Chat.OpenArchived("old-room", "saved"); rig.Form.RefreshChat();
                var rows = rig.Form.Chat.Rows.Where(r => r.Kind == RowKind.Emote).ToList();
                A.Eq(2, rows.Count, "both earlier emote groups remain");
                A.True(rows[0].Parts.Any(p => p.Kind == PartKind.Image && p.Text == first), "earlier 491 chat shows its picture, not its name");
                A.True(rows[1].Parts.Any(p => p.Kind == PartKind.Image && p.Text == second), "earlier 502 chat shows its picture, not its name");
            }
            using (var restarted = new UiRig("game-change-keep", 0, root))
                A.Eq("sleep", restarted.Host.Emotes.Find("502").Name, "saved names are still there after the app restarts");
        }

        private static void Status(UiRig rig, string producer, string chestState, string chestReason, bool chestArea)
        {
            rig.Clock.Now = rig.Clock.Now.AddSeconds(1);
            rig.Game.Producer = producer;
            rig.Game.Areas["Chest"] = chestArea;
            rig.Game.WriteStatus(rig.Clock.Now);
            var file = Path.Combine(rig.Dir, "exchange", Exchange.StatusFile);
            var status = Json.Obj(Json.Parse(File.ReadAllText(file)));
            status["chest"] = new Dictionary<string, object> { { "state", chestState }, { "reason", chestReason } };
            File.WriteAllText(file, Json.Write(status));
            rig.Form.Tick();
            Shell.Link.UpdateNotices();
        }

        [Test("95-2.6,80-1,0.1.15-상자사유")]
        public static void OlderConnectorThatStopsChestsAsksForTheConnectorUpdate()
        {
            using (var rig = new UiRig("chest-connector-behind", 0))
            {
                var L = (Func<string, string>)rig.Host.Prefs.L;
                rig.Host.Prefs.Settings.Set("auto.chest", true);
                rig.Host.Chat.Areas.SetStatic(FeatureArea.Chest, true);   // the embedded contract accepts these game files
                Status(rig, "0.1.8", "unsupported", "unverified-build", true);
                A.True(Shell.Link.ChestNeedsComponentUpdate(), "older running connector + accepted game files");
                A.True(Shell.Link.AutomationStatus().EndsWith(L("auto.status.ComponentUpdate")), "the chest line names the connector update: " + Shell.Link.AutomationStatus());
                var notice = rig.Form.Notices.Get(NoticeKind.Connection);
                A.True(notice != null && notice.Key == "link:chest-component-update", "the one notice line says it");
                A.Eq(L("auto.status.ComponentUpdate"), notice.Text, "notice text");
                A.Eq(L("flow.setup"), notice.ActionText, "the button opens connection setup");

                Status(rig, "0.1.8", "unsupported", null, false);
                A.True(Shell.Link.ChestNeedsComponentUpdate(), "the old connector's own area check also counts");

                Status(rig, Exchange.ComponentVersion, "unsupported", "unverified-build", true);
                A.False(Shell.Link.ChestNeedsComponentUpdate(), "the current connector stopping chests is a support problem, not an update");
                A.True(Shell.Link.AutomationStatus().EndsWith(L("auto.status.Unsupported")), "then the line keeps the unsupported text");
                A.False(rig.Form.Notices.Get(NoticeKind.Connection) != null && rig.Form.Notices.Get(NoticeKind.Connection).Key == "link:chest-component-update", "no update notice for the current connector");

                rig.Host.Chat.Areas.SetStatic(FeatureArea.Chest, false);   // the embedded contract also refuses these files
                Status(rig, "0.1.8", "unsupported", "unverified-build", true);
                A.False(Shell.Link.ChestNeedsComponentUpdate(), "updating cannot help when the embedded contract refuses the files");

                rig.Host.Chat.Areas.SetStatic(FeatureArea.Chest, true);
                Status(rig, "0.1.8", "waiting", null, true);
                A.False(Shell.Link.ChestNeedsComponentUpdate(), "an older connector that still opens chests is left alone");

                Status(rig, "0.1.8", "unsupported", "unverified-build", true);
                rig.Host.Prefs.Settings.Set("auto.chest", false);
                Shell.Link.UpdateNotices();
                A.False(rig.Form.Notices.Get(NoticeKind.Connection) != null && rig.Form.Notices.Get(NoticeKind.Connection).Key == "link:chest-component-update", "no notice while chest automation is off");
            }
        }
    }
}
