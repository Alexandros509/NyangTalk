using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using NyangTalk.Adapters.Storage;
using NyangTalk.App;
using NyangTalk.App.Rendering;
using NyangTalk.Domain.Appearance;
using NyangTalk.Domain.Conversation;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    /// <summary>70-SPEC 2.2 (2026-12-03) "마지막 그림 남기기" and the size of the initial circle; 수락 검사 8–11.</summary>
    public static class PortraitKeepTests
    {
        private static void Publish(UiRig rig, params object[] members)
        {
            var appearance = Exchange.Header(Exchange.ComponentVersion); appearance["lobby_id"] = rig.Game.LobbyId;
            appearance["members"] = members.ToList();
            File.WriteAllText(Path.Combine(rig.Dir, "exchange", Exchange.AppearanceFile), Json.Write(appearance));
        }
        private static Dictionary<string, object> Member(string id, string skin, string file)
        { return new Dictionary<string, object> { { "steam_id", id }, { "skin", skin }, { "hat", "1" }, { "portrait", file == null ? null : Exchange.PortraitDir + "/" + file } }; }
        private static void Apply(UiRig rig)
        { typeof(NyangTalk.App.MainForm).GetMethod("UpdatePortraits", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(rig.Form, null); }

        /// <summary>A 128×128 picture, transparent except a coloured box (like a cat: wider than tall).</summary>
        private static void Cat(string path, Color color, RectangleF box)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var image = new Bitmap(128, 128, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(image)) { g.Clear(Color.Transparent); using (var b = new SolidBrush(color)) g.FillRectangle(b, box.X * 128, box.Y * 128, box.Width * 128, box.Height * 128); }
                image.Save(path, ImageFormat.Png);
            }
        }
        private static readonly RectangleF CatBox = new RectangleF(0.125f, 0.3125f, 0.8125f, 0.5f);

        private static int Pixel(Image img) { return ((Bitmap)img).GetPixel(64, 80).ToArgb(); }

        [Test("70-3.8,portrait")]
        public static void LastPictureStaysAfterLeavingDisconnectRoomChangeRestartAndInArchives()
        {
            string dir, member, kept;
            using (var rig = new UiRig("portrait-keep", 5))
            {
                dir = rig.Dir;
                rig.Host.Prefs.Settings.Set("char.show", true);
                member = rig.Game.Members[0][0];
                var source = Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir, "7_1.png");
                Cat(source, Color.Green, CatBox);
                Publish(rig, Member(member, "7", "7_1.png")); Apply(rig);
                A.Eq(Color.Green.ToArgb(), Pixel(rig.Form.Chat.Portrait(member)), "picture shown");
                kept = rig.Host.Portraits.For(member).File;
                A.True(rig.Host.PortraitFiles.Owns(kept) && File.Exists(kept), "a copy is kept in the app data");

                Publish(rig); Apply(rig);
                A.True(rig.Form.Chat.Portrait(member) != null, "the person left the room: picture stays");
                File.Delete(source);
                rig.Game.GameSession = "another-game-session"; rig.Step(); Apply(rig);
                A.True(rig.Form.Chat.Portrait(member) != null && File.Exists(kept), "the game reconnected without the component's copy: picture stays");
                rig.Game.LobbyId = "different-live-lobby"; rig.Step(); Apply(rig);
                A.True(rig.Form.Chat.Portrait(member) != null, "I moved to another room: picture stays");
                rig.Host.Chat.OpenArchived("old-room", "Earlier conversation");
                A.True(rig.Form.Chat.Portrait(member) != null, "saved conversations use the same picture");
                rig.Host.Chat.CloseArchived();
                for (int i = 0; i < 40; i++) rig.Step();
                A.True(File.Exists(kept), "nothing removes a picture that is still a person's last picture");
                rig.Form.Close();
                A.True(File.Exists(kept), "closing the app keeps it");
            }
            using (var again = new UiRig("portrait-keep", 0, dir))
            {
                A.True(again.Host.Portraits.For(member) != null, "restart: the saved list brings the picture back");
                A.Eq(Color.Green.ToArgb(), Pixel(again.Form.Chat.Portrait(member)), "restart: same picture drawn");
            }
        }

        [Test("70-3.8,70-2.2,portrait")]
        public static void ChangedLookReplacesThePictureAfterTheGrace()
        {
            using (var rig = new UiRig("portrait-replace", 0))
            {
                rig.Host.Prefs.Settings.Set("char.show", true);
                string member = rig.Game.Members[0][0], folder = Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir);
                Cat(Path.Combine(folder, "1_1.png"), Color.Green, CatBox);
                Publish(rig, Member(member, "1", "1_1.png")); Apply(rig);
                var first = rig.Host.Portraits.For(member).File;
                Cat(Path.Combine(folder, "2_1.png"), Color.Blue, CatBox);
                Publish(rig, Member(member, "2", "2_1.png")); Apply(rig);
                A.Eq(Color.Blue.ToArgb(), Pixel(rig.Form.Chat.Portrait(member)), "new look replaces the picture");
                A.True(File.Exists(first), "the replaced picture waits 30 s");
                rig.Clock.Now = rig.Clock.Now.AddSeconds(31); Apply(rig);
                A.False(File.Exists(first), "then it is removed");
            }
        }

        [Test("70-3.9,portrait")]
        public static void RetentionClearButtonAndDisplayOff()
        {
            using (var rig = new UiRig("portrait-clear", 0))
            {
                rig.Host.Prefs.Settings.Set("char.show", true);
                rig.Host.Prefs.Settings.Set("chat.retentionDays", 30);
                string a = rig.Game.Members[0][0], b = rig.Game.Members[1][0], folder = Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir);
                Cat(Path.Combine(folder, "1_1.png"), Color.Green, CatBox); Cat(Path.Combine(folder, "2_1.png"), Color.Blue, CatBox);
                Publish(rig, Member(a, "1", "1_1.png"), Member(b, "2", "2_1.png")); Apply(rig);
                string fa = rig.Host.Portraits.For(a).File, fb = rig.Host.Portraits.For(b).File;

                rig.Host.Prefs.Settings.Set("char.show", false); Apply(rig);
                A.True(File.Exists(fa) && File.Exists(fb), "turning the display off keeps the files");
                rig.Host.Prefs.Settings.Set("char.show", true);

                rig.Clock.Now = rig.Clock.Now.AddDays(20); Publish(rig, Member(b, "2", "2_1.png")); Apply(rig);
                rig.Clock.Now = rig.Clock.Now.AddDays(11);
                rig.Host.Docs.Save("retention", new Dictionary<string, object>());
                rig.Form.RunRetention(); Apply(rig);
                rig.Clock.Now = rig.Clock.Now.AddSeconds(31); Apply(rig);
                A.False(File.Exists(fa), "not seen within 30 days: picture removed");
                A.True(File.Exists(fb) && rig.Host.Portraits.For(a) == null, "seen within 30 days: kept; the other now gets an initial circle");

                using (var settings = SettingsWindowTests.Open(rig))
                {
                    settings.ShowCategory("char");
                    var button = settings.Area.Content.Controls.OfType<Button>().Single(x => x.Text == rig.Host.Prefs.L("char.clearPictures"));
                    settings.Area.EnsureVisible(button);
                    button.PerformClick();
                    System.Windows.Forms.Application.DoEvents();
                    A.True(settings.Area.Content.Controls.OfType<Label>().Any(l => l.Text == string.Format(rig.Host.Prefs.L("char.picturesCleared"), 3)),
                        "the result is shown in the window: kept picture + 2 component copies");
                }
                A.False(File.Exists(fb), "'고양이 그림 지우기' removes every kept picture");
                A.Eq(0, Directory.GetFiles(folder, "*.png").Length, "and the component's copies");
                A.True(rig.Host.Portraits.For(b) == null && rig.Form.Chat.Portrait(b) == null, "nothing left to draw");
            }
        }

        [Test("70-3.5,portrait")]
        public static void SavedListFormatsAreReadSafely()
        {
            var dir = Ctx.NewDir("portrait-formats");
            var docs = new JsonDocumentStore(Path.Combine(dir, "data"));
            var store = new PortraitStore(docs, Path.Combine(dir, "portraits"));
            var reports = new List<string>(); store.Report = reports.Add;
            var cache = new PortraitCache();
            A.Eq(0, store.Load(cache, Fake.T0), "no list yet: empty");
            docs.Save(PortraitStore.DocName, new Dictionary<string, object> { { "version", 99L }, { "looks", new List<object>() } });
            A.Eq(0, store.Load(cache, Fake.T0), "newer format: starts empty");
            A.True(reports.Any(r => r.Contains("unknown list format")), "and says so in the log");
            Directory.CreateDirectory(Path.Combine(dir, "portraits"));
            Cat(Path.Combine(dir, "portraits", "ok.png"), Color.Green, CatBox);
            Cat(Path.Combine(dir, "outside.png"), Color.Red, CatBox);
            docs.Save(PortraitStore.DocName, new Dictionary<string, object>
            {
                { "version", 1L },
                { "looks", new List<object> {
                    new Dictionary<string, object> { { "skin", "1" }, { "hat", "1" }, { "file", "ok.png" }, { "box", new List<object> { 0.1, 0.3, 0.8, 0.5 } } },
                    new Dictionary<string, object> { { "skin", "2" }, { "hat", "1" }, { "file", @"..\outside.png" } },
                    new Dictionary<string, object> { { "skin", "3" }, { "hat", "1" }, { "file", "missing.png" } },
                    "not an entry" } },
                { "people", new List<object> { new Dictionary<string, object> { { "id", "p" }, { "good", new List<object> { "1", "1" } }, { "seen", "bad time" } } } }
            });
            A.Eq(1, store.Load(cache, Fake.T0), "only the picture inside the folder that exists is restored");
            A.Eq("ok.png", Path.GetFileName(cache.For("p").File), "the person gets it back");
            A.Eq(0.8, cache.For("p").Box.W, "measured box restored");
            A.Eq(0, cache.Prune(Fake.T0.AddDays(1), 30), "an unreadable 'seen' time counts as seen at load, so it is not pruned");

            // a broken source is reported once and not read again until the file changes
            var source = Path.Combine(dir, "broken.png");
            File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });
            A.True(store.Import(cache, new AppearanceKey("9", "9"), source, Fake.T0) == null, "broken picture not kept");
            A.True(store.Import(cache, new AppearanceKey("9", "9"), source, Fake.T0) == null, "still not kept");
            A.Eq(1, reports.Count(r => r.Contains("not a readable picture")), "reported once");
            Cat(source, Color.Blue, CatBox);
            A.True(store.Import(cache, new AppearanceKey("9", "9"), source, Fake.T0) != null, "a rewritten file is tried again");

            // a newer app's list is not saved over
            docs.Save(PortraitStore.DocName, new Dictionary<string, object> { { "version", 2L }, { "future", "kept" } });
            var newer = new PortraitStore(docs, Path.Combine(dir, "portraits"));
            newer.Load(new PortraitCache(), Fake.T0);
            newer.Save(cache);
            string ignored;
            A.Eq("kept", Json.Str(docs.Load(PortraitStore.DocName, out ignored), "future"), "newer list left untouched");
            store.Delete(new[] { Path.Combine(dir, "outside.png") });
            A.True(File.Exists(Path.Combine(dir, "outside.png")), "never deletes outside the kept-pictures folder");
        }

        [Test("70-3.10,portrait,layout")]
        public static void InitialCircleIsAsLargeAsTheVisibleCat()
        {
            VisibleBox measured;
            using (var image = new Bitmap(128, 128, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(image)) { g.Clear(Color.Transparent); g.FillRectangle(Brushes.Green, CatBox.X * 128, CatBox.Y * 128, CatBox.Width * 128, CatBox.Height * 128); }
                measured = PortraitStore.Measure(image);
                A.True(Math.Abs(measured.H - CatBox.Height) < 0.01 && Math.Abs(measured.W - CatBox.Width) < 0.01, "measurement finds the visible part");
                using (var transparent = new Bitmap(128, 128, PixelFormat.Format32bppArgb))
                using (var m = new Measurer())
                {
                    var layout = new ChatLayout(m);
                    foreach (var shape in new[] { ChatShape.Bubble, ChatShape.Card, ChatShape.Compact })
                    foreach (var size in new[] { "small", "normal", "large" })
                    {
                        var style = new RenderStyle { Shape = shape, CatSize = size, CatVisible = measured };
                        var message = new ChatMessage { Id = "c", SenderId = "sample", SenderName = "보리", Body = "안녕", TimestampUtc = Fake.T0 };
                        var row = layout.Lay(new MessageItem { Message = message, TimestampUtc = Fake.T0 }, 400, style);
                        var cell = row.Parts.Single(p => p.Kind == PartKind.Avatar).Rect;
                        Func<Func<string, Image>, Bitmap> paint = portrait =>
                        {
                            var bmp = new Bitmap(400, row.Height + 4, PixelFormat.Format32bppArgb);
                            using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.White); ChatPainter.Paint(g, row, 0, 400, style, m, portrait, false, false); }
                            return bmp;
                        };
                        using (var empty = paint(id => transparent))
                        using (var circle = paint(id => null))
                        using (var cat = paint(id => image))
                        {
                            var c = Diff(empty, circle, cell); var k = Diff(empty, cat, cell);
                            string label = shape + "/" + size + " cell " + cell.Height + " circle " + c + " cat " + k;
                            A.True(c.Height > 0 && k.Height > 0, label + ": both the circle and the cat were drawn");
                            Ctx.Measurements.Add("70-3.10 " + label);
                            A.True(Math.Abs(c.Height - k.Height) <= 1, label + ": same height as the visible cat");
                            A.True(Math.Abs((c.Top + c.Bottom) - (k.Top + k.Bottom)) <= 2 && Math.Abs((c.Left + c.Right) - (k.Left + k.Right)) <= 2, label + ": same centre");
                            A.True(c.Height < cell.Height * 0.75, label + ": does not fill the whole square");
                        }
                    }
                }
            }
        }

        private static Rectangle Diff(Bitmap a, Bitmap b, Rectangle area)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int y = area.Top; y < area.Bottom; y++)
                for (int x = area.Left; x < area.Right; x++)
                {
                    Color p = a.GetPixel(x, y), q = b.GetPixel(x, y);
                    if (Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B) < 96) continue;   // ignore faint antialiased edges
                    minX = Math.Min(minX, x); minY = Math.Min(minY, y); maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                }
            return maxX < 0 ? Rectangle.Empty : Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
        }

        [Test("70-3.11,portrait,privacy")]
        public static void PicturesAndTheirPathsStayOutOfExportLogAndDiagnostics()
        {
            using (var rig = new UiRig("portrait-private", 5))
            {
                rig.Host.Prefs.Settings.Set("char.show", true);
                string member = rig.Game.Members[0][0], folder = Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir);
                Cat(Path.Combine(folder, "1_1.png"), Color.Green, CatBox);
                Publish(rig, Member(member, "1", "1_1.png")); Apply(rig);
                var kept = rig.Host.Portraits.For(member).File;
                // a kept picture that cannot be replaced (locked) is reported, without its path
                using (new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    File.Delete(Path.Combine(folder, "1_1.png"));
                    rig.Host.PortraitFiles.Delete(new[] { kept });
                }
                var texts = new List<string> { rig.Host.Chat.Export(TimeZoneInfo.Utc), Shell.Link.Diagnostics() };
                texts.AddRange(rig.Host.RecentLog(200));
                var logDir = Path.Combine(rig.Dir, "logs");
                if (Directory.Exists(logDir)) texts.AddRange(Directory.GetFiles(logDir).Select(File.ReadAllText));
                A.True(rig.Host.RecentLog(200).Any(l => l.Contains("portraits: delete failed")), "the failure itself is logged");
                foreach (var t in texts)
                {
                    A.False(t.IndexOf(rig.Host.PortraitFiles.Folder, StringComparison.OrdinalIgnoreCase) >= 0, "no kept-picture folder in: " + t.Substring(0, Math.Min(80, t.Length)));
                    A.False(t.IndexOf(Path.GetFileName(kept), StringComparison.OrdinalIgnoreCase) >= 0, "no picture file name");
                    A.False(t.IndexOf(".png", StringComparison.OrdinalIgnoreCase) >= 0, "no picture file at all");
                }
            }
        }
    }
}
