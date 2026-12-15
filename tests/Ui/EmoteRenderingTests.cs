using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using NyangTalk.App;
using NyangTalk.App.Controls;
using NyangTalk.App.Rendering;
using NyangTalk.Adapters.Storage;
using NyangTalk.Application;
using NyangTalk.Domain.Conversation;
using NyangTalk.Domain.Preferences;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class EmoteRenderingTests
    {
        [Test("emote,aspect,render")]
        public static void TallWideAndSquareImagesKeepTheirAspectInTheActualPainter()
        {
            using (var measure = new Measurer())
            foreach (var size in new[] { new Size(16, 64), new Size(64, 16), new Size(48, 48) })
            using (var source = new Bitmap(size.Width, size.Height))
            using (var bitmap = new Bitmap(70, 70))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                using (var sg = Graphics.FromImage(source)) sg.Clear(Color.Red);
                graphics.Clear(Color.White);
                var row = new Row { Height = 70 };
                row.Parts.Add(new Part { Kind = PartKind.Image, Text = "sample", Rect = new Rectangle(3, 3, 64, 64) });
                ChatPainter.Paint(graphics, row, 0, 70, new RenderStyle(), measure, null, false, false, file => source);
                int left = 70, right = -1, top = 70, bottom = -1;
                for (int y = 0; y < 70; y++) for (int x = 0; x < 70; x++)
                { var c = bitmap.GetPixel(x, y); if (c.R > 200 && c.G < 80 && c.B < 80) { left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y); } }
                var fit = PictureGeometry.Contain(size.Width, size.Height, 64, 64);
                A.True(Math.Abs((right - left + 1) - fit.Width) <= 1 && Math.Abs((bottom - top + 1) - fit.Height) <= 1, size + " preserves its native proportions");
                A.True(Math.Abs((left + right) / 2.0 - 34.5) <= 1 && Math.Abs((top + bottom) / 2.0 - 34.5) <= 1, "centred inside the emote cell");
                var exporter = PictureGeometry.Contain(size.Width, size.Height, 1, 1);
                A.True(Math.Abs(exporter.Width / exporter.Height - size.Width / (double)size.Height) < 0.00001, "Unity normalized export preserves the same aspect");
            }
            A.Eq(0.0, PictureGeometry.Contain(0, 10, 1, 1).Width, "invalid source is empty");
        }

        [Test("emote,layout,wrap")]
        public static void LargeGroupedEmotesWrapWithinBubblesCardsAndCompactRows()
        {
            using (var measure = new Measurer())
            {
                var layout = new ChatLayout(measure) { EmoteOf = id => new EmoteInfo { File = "sample", Name = "Emote" }, ImageExists = file => true };
                var group = new EmoteGroupItem { Mode = EmoteGroupMode.AllOnOneLine, TimestampUtc = DateTime.UtcNow };
                group.Members.Add(Fake.Emote("person", "553", 1));
                for (int i = 0; i < 12; i++) group.Entries.Add(new EmoteCount { SenderId = "person" + i, SenderName = "긴 별명 Long nickname", EmoteId = "553", Count = i == 0 ? int.MaxValue : i + 2 });
                foreach (var shape in new[] { ChatShape.Bubble, ChatShape.Card, ChatShape.Compact })
                foreach (int fontSize in new[] { 8, 11, 16 })
                foreach (int emoteSize in new[] { 16, 28, 64 })
                foreach (int width in new[] { 200, 320 })
                {
                    var row = layout.Lay(group, width, new RenderStyle { Shape = shape, ShowCats = false, FontSize = fontSize, EmoteSize = emoteSize });
                    var images = row.Parts.Where(p => p.Kind == PartKind.Image).ToList();
                    A.Eq(12, images.Count, "no grouped emote disappears");
                    foreach (var part in row.Parts.Where(p => p.Kind == PartKind.Image || p.Kind == PartKind.Text))
                        A.True(part.Rect.Left >= 0 && part.Rect.Right <= width && part.Rect.Top >= 0 && part.Rect.Bottom <= row.Height, shape + "/" + fontSize + "/" + emoteSize + " content fits: " + part.Rect);
                    A.True(images.Select(p => p.Rect.Y).Distinct().Count() > 1, "large groups wrap instead of widening the row");
                }
            }
        }

        [Test("emote,history,migration")]
        public static void RepairedImagesReplaceLegacyPathsWithoutDeletingEarlierHistory()
        {
            var root = Ctx.NewDir("emote-aspect-repair"); var exchange = Path.Combine(root, "exchange");
            var old = Path.Combine(exchange, "emotes", "553.png"); var current = Path.Combine(exchange, Exchange.EmotePicture(553).Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(old));
            using (var image = new Bitmap(64, 64)) image.Save(old, ImageFormat.Png);
            var catalog = new EmoteCatalog(new JsonDocumentStore(Path.Combine(root, "data")), exchange);
            var live = new Dictionary<string, EmoteInfo> { { "553", new EmoteInfo { Name = "Mark Exclamation Emoji" } } };
            catalog.Remember(live); A.Eq(old, catalog.Find("553").File, "old export remains until repair is ready");
            int generation = catalog.Generation;
            Directory.CreateDirectory(Path.GetDirectoryName(current)); using (var image = new Bitmap(64, 64)) image.Save(current, ImageFormat.Png);
            A.True(catalog.Remember(live) && catalog.Generation > generation, "path replacement invalidates the desktop cache even though both files exist");
            A.Eq(current, catalog.Find("553").File, "history prefers the repaired export"); A.True(File.Exists(old), "legacy picture is preserved");
            var restarted = new EmoteCatalog(new JsonDocumentStore(Path.Combine(root, "data")), exchange);
            A.Eq(current, restarted.Find("553").File, "repaired history survives restart without live metadata");
            A.Eq<EmoteInfo>(null, restarted.Find("../553"), "no path traversal");
        }

        [Test("emote,settings,preview")]
        public static void SizeEditorUpdatesThePreviewAndChatAndPersistsAcrossRestart()
        {
            using (var rig = new UiRig("emote-size-editor", 0))
            using (var form = SettingsWindowTests.Open(rig, 560, 420))
            {
                form.ShowCategory("emote");
                var view = form.Area.Content.Controls.OfType<ChatView>().First();
                A.Eq(28, view.Rows.SelectMany(r => r.Parts).First(p => p.Kind == PartKind.Image).Rect.Width, "existing default size");
                var editor = (ThemedStepper)form.Editor("chat.emoteSize");
                for (int i = 0; i < 9; i++) typeof(ThemedStepper).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(editor, new object[] { new KeyEventArgs(Keys.Up) });
                System.Windows.Forms.Application.DoEvents();
                A.Eq(64, rig.Host.Prefs.Settings.GetInt("chat.emoteSize"), "actual editor commits the size");
                A.Eq(64, view.Rows.SelectMany(r => r.Parts).First(p => p.Kind == PartKind.Image).Rect.Width, "preview changes immediately");
                A.Eq(64, rig.Form.Chat.Style.EmoteSize, "main chat changes immediately");
                rig.Host.Prefs.Settings.Set("chat.emoteDisplay", "name"); A.False(editor.Enabled, "image size is disabled for names");
                rig.Host.Prefs.Settings.Set("chat.emoteDisplay", "image"); A.True(editor.Enabled, "image size is available again");
                A.False(rig.Host.Prefs.Settings.Set("chat.emoteSize", "65"), "range validated");
                var loaded = new PreferencesService(new JsonDocumentStore(Path.Combine(rig.Dir, "data")));
                loaded.Load();
                A.Eq(64, loaded.Settings.GetInt("chat.emoteSize"), "saved size survives restart");
            }
        }
    }
}
