using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using NyangTalk.App.Rendering;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class PortraitArrivalTests
    {
        private static void Publish(UiRig rig, string skin, string name, int memberIndex = 0)
        {
            var appearance = Exchange.Header(Exchange.ComponentVersion); appearance["lobby_id"] = rig.Game.LobbyId;
            appearance["members"] = new object[] { new Dictionary<string, object> { { "steam_id", rig.Game.Members[memberIndex][0] }, { "skin", skin }, { "hat", "none" }, { "portrait", Exchange.PortraitDir + "/" + name } } };
            File.WriteAllText(Path.Combine(rig.Dir, "exchange", Exchange.AppearanceFile), Json.Write(appearance));
        }
        private static void Apply(UiRig rig)
        { typeof(NyangTalk.App.MainForm).GetMethod("UpdatePortraits", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(rig.Form, null); }
        private static void Picture(string path, Color color)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var image = new Bitmap(16, 16)) { using (var g = Graphics.FromImage(image)) g.Clear(color); image.Save(path, ImageFormat.Png); }
        }
        [Test("portrait,latency,repaint")]
        public static void AnAlreadyCachedLookRepaintsForANewSenderWithoutAnotherMessage()
        {
            using (var rig = new UiRig("portrait-shared-look", 10))
            {
                rig.Host.Prefs.Settings.Set("char.show", true);
                Picture(Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir, "shared.png"), Color.Green);
                Publish(rig, "same-look", "shared.png"); Apply(rig);
                string newSender = rig.Game.Members[1][0]; A.True(rig.Form.Chat.Portrait(newSender) == null, "sender initially has no image");
                int repaints = 0; rig.Form.Chat.Invalidated += (sender, args) => repaints++;
                var rows = rig.Form.Chat.Rows.ToArray();
                Publish(rig, "same-look", "shared.png", 1); Apply(rig);
                A.True(rig.Form.Chat.Portrait(newSender) != null, "reuse the ready picture for the same look");
                A.True(repaints > 0, "new sender image requests repaint even when the file was already cached");
                A.True(rows.Zip(rig.Form.Chat.Rows, ReferenceEquals).All(same => same), "cached reuse keeps message geometry");
            }
        }
        [Test("portrait,latency,scope")]
        public static void ArchiveNavigationKeepsLivePicturesButGameAndLobbyChangesClearThem()
        {
            using (var rig = new UiRig("portrait-live-scope", 10))
            {
                rig.Host.Prefs.Settings.Set("char.show", true);
                string file = Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir, "scope.png");
                Picture(file, Color.Green); Publish(rig, "scope", "scope.png"); Apply(rig);
                string member = rig.Game.Members[0][0];
                rig.Host.Chat.OpenArchived("old-room", "Earlier conversation");
                A.True(File.Exists(file), "viewing history does not delete the live portrait");
                rig.Host.Chat.CloseArchived();
                A.True(File.Exists(file) && rig.Form.Chat.Portrait(member) != null, "returning to the same lobby needs no regeneration");
                rig.Game.GameSession = "another-game-session"; rig.Step();
                A.False(File.Exists(file), "new game session clears old generated portraits even in the same lobby");
                Picture(file, Color.Blue); Publish(rig, "scope", "scope.png"); Apply(rig);
                rig.Host.Chat.OpenArchived("old-room", "Earlier conversation");
                rig.Game.LobbyId = "different-live-lobby"; rig.Step();
                A.False(File.Exists(file), "an actual lobby change clears pictures even while viewing history");
            }
        }
        [Test("portrait,latency,recovery")]
        public static void DelayedReplacementKeepsTheLastGoodImageAndAppearsWithoutANewMessage()
        {
            using (var rig = new UiRig("portrait-delayed-file", 30))
            {
                rig.Host.Prefs.Settings.Set("char.show", true); rig.Form.RefreshChat();
                var rows = rig.Form.Chat.Rows.ToArray();
                string folder = Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir);
                Picture(Path.Combine(folder, "old.png"), Color.Green); Publish(rig, "old", "old.png"); Apply(rig);
                string member = rig.Game.Members[0][0];
                A.Eq(Color.Green.ToArgb(), ((Bitmap)rig.Form.Chat.Portrait(member)).GetPixel(0, 0).ToArgb(), "first image ready");
                Publish(rig, "new", "late.png"); Apply(rig);
                A.Eq(Color.Green.ToArgb(), ((Bitmap)rig.Form.Chat.Portrait(member)).GetPixel(0, 0).ToArgb(), "missing new file keeps the previous image");
                Picture(Path.Combine(folder, "late.png"), Color.Blue); Apply(rig);
                A.Eq(Color.Blue.ToArgb(), ((Bitmap)rig.Form.Chat.Portrait(member)).GetPixel(0, 0).ToArgb(), "completed replacement becomes visible without another chat message");
                A.True(rows.Zip(rig.Form.Chat.Rows, ReferenceEquals).All(same => same), "late image does not reflow or replace chat rows");
            }
        }
        [Test("portrait,latency,selection")]
        public static void LatePortraitsAppearWithoutRebuildingMessageRows()
        {
            using (var rig = new UiRig("portrait-arrival", 3000))
            {
                for (int i = 0; i < 15; i++) rig.Step(); // bounded receive batches, then expand the saved conversation
                rig.Host.Prefs.Settings.Set("char.show", true);
                while (rig.Host.Chat.CanShowMore) rig.Host.Chat.ShowMore();
                rig.Form.RefreshChat();
                var before = rig.Form.Chat.Rows.Where(r => r.Kind == RowKind.Message).ToArray();
                A.True(before.Length > 1000, "exercise an expanded conversation");
                rig.Form.Chat.SelectedKey = before[before.Length / 2].Key;
                string selected = rig.Form.Chat.SelectedKey; int scroll = rig.Form.Chat.ScrollOffset;
                var rows = new List<object>();
                string folder = Path.Combine(rig.Dir, "exchange", Exchange.PortraitDir); Directory.CreateDirectory(folder);
                int n = 0;
                foreach (var member in rig.Game.Members)
                {
                    string name = "arrival-" + (++n) + ".png", path = Path.Combine(folder, name);
                    using (var image = new Bitmap(16, 16)) { using (var g = Graphics.FromImage(image)) g.Clear(Color.Coral); image.Save(path, ImageFormat.Png); }
                    rows.Add(new Dictionary<string, object> { { "steam_id", member[0] }, { "skin", "skin-" + n }, { "hat", "hat" }, { "portrait", Exchange.PortraitDir + "/" + name } });
                }
                var appearance = Exchange.Header(Exchange.ComponentVersion); appearance["lobby_id"] = rig.Game.LobbyId; appearance["members"] = rows;
                File.WriteAllText(Path.Combine(rig.Dir, "exchange", Exchange.AppearanceFile), Json.Write(appearance));
                var watch = Stopwatch.StartNew();
                typeof(NyangTalk.App.MainForm).GetMethod("UpdatePortraits", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(rig.Form, null);
                watch.Stop();
                var after = rig.Form.Chat.Rows.Where(r => r.Kind == RowKind.Message).ToArray();
                int rebuilt = before.Zip(after, (a, b) => ReferenceEquals(a, b) ? 0 : 1).Sum();
                Console.WriteLine("PORTRAIT arrival: rows=" + before.Length + " images=" + n + " rebuilt=" + rebuilt + " apply_ms=" + watch.Elapsed.TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                A.True(rig.Form.Chat.Portrait(rig.Game.Members[0][0]) != null, "the new image is immediately available to the painter");
                A.Eq(0, rebuilt, "portrait pixels do not change message geometry");
                A.Eq(selected, rig.Form.Chat.SelectedKey, "selection remains stable");
                A.Eq(scroll, rig.Form.Chat.ScrollOffset, "scroll remains stable");
            }
        }
    }
}
