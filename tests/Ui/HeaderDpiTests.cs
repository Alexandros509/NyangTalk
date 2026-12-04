using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using NyangTalk.App;
using NyangTalk.App.Rendering;

namespace NyangTalk.Tests
{
    /// <summary>0.1.15: the status line under the room name is never clipped or drawn over by the chat at 150–200 %.</summary>
    public static class HeaderDpiTests
    {
        /// <summary>
        /// What WinForms PerMonitorV2 does on WM_DPICHANGED: scales the control bounds by the ratio. On .NET Framework the
        /// explicitly set header fonts keep their size (the 0.1.14 screenshot: a header about 2/3 of its minimum height
        /// with full-size text); <paramref name="fontsToo"/> covers a runtime that scales them as well.
        /// </summary>
        private static void MoveToMonitor(MainForm f, ref int dpi, int next, bool fontsToo)
        {
            float k = next / (float)dpi;
            f.DpiOverride = () => next;
            f.Scale(new SizeF(k, k));
            if (fontsToo)
                foreach (var label in new Control[] { f.RoomTitle, f.RoomSub })
                    label.Font = new Font(label.Font.FontFamily, label.Font.Size * k, label.Font.Style, label.Font.Unit);
            f.AfterDisplayScaleChanged();   // what OnDpiChanged runs after WinForms scaled the window
            System.Windows.Forms.Application.DoEvents();
            dpi = next;
        }

        private static int Ink(Bitmap b, Rectangle r, Color back)
        {
            int n = 0;
            for (int y = Math.Max(0, r.Top); y < Math.Min(b.Height, r.Bottom); y++)
                for (int x = Math.Max(0, r.Left); x < Math.Min(b.Width, r.Right); x++)
                {
                    var c = b.GetPixel(x, y);
                    if (Math.Abs(c.R - back.R) + Math.Abs(c.G - back.G) + Math.Abs(c.B - back.B) > 60) n++;
                }
            return n;
        }

        private static void Fits(MainForm f, string where)
        {
            var sub = f.RoomSub;
            A.True(sub.Text.Length > 0, where + ": the status line has text");
            A.True(f.RoomTitle.Top >= 0 && sub.Top >= f.RoomTitle.Bottom - 1, where + ": status line is under the room name");
            A.True(sub.Bottom <= f.Header.ClientSize.Height, where + ": status line inside the header (" + sub.Bottom + " > " + f.Header.ClientSize.Height + ")");
            int textH = TextLayout.MeasureText(sub.Text, sub.Font, Size.Empty, TextLayout.Flags).Height;
            A.True(sub.Height >= textH, where + ": status line tall enough for its font (" + sub.Height + " < " + textH + ")");
            var header = f.RectangleToClient(f.Header.RectangleToScreen(f.Header.ClientRectangle));
            var chat = f.RectangleToClient(f.Chat.RectangleToScreen(f.Chat.ClientRectangle));
            A.True(chat.Top >= header.Bottom, where + ": the first chat row starts below the header (" + chat.Top + " < " + header.Bottom + ")");
            HeaderChecks.NoOverlap(f, where);
            // picture check: the status line's ink inside the drawn header equals its unclipped drawing
            using (var whole = new Bitmap(f.Header.Width, f.Header.Height))
            using (var alone = new Bitmap(sub.Width, sub.Height))
            {
                f.Header.DrawToBitmap(whole, new Rectangle(Point.Empty, whole.Size));
                sub.DrawToBitmap(alone, new Rectangle(Point.Empty, alone.Size));
                int expected = Ink(alone, new Rectangle(Point.Empty, alone.Size), sub.BackColor);
                int drawn = Ink(whole, sub.Bounds, sub.BackColor);
                A.True(expected > 0, where + ": the status line drew text");
                A.True(drawn >= expected * 95 / 100, where + ": no part of the status line is cut off (" + drawn + " of " + expected + " pixels)");
            }
        }

        [Test("30-3,90-1.5,0.1.15-헤더DPI")]
        public static void StatusLineFitsAt150To200PercentAndAfterMonitorMoves()
        {
            using (var rig = new UiRig("header-dpi", 20))
            {
                var f = rig.Form;
                rig.Step();
                int dpi = f.DeviceDpiSafe;
                foreach (int points in new[] { 9, 11, 16 })
                {
                    rig.Host.Prefs.Settings.Set("screen.fontSize", points);
                    rig.Step();
                    // straight after the scale change, and after a move between a 150 % and a 100 % monitor
                    foreach (bool fontsToo in new[] { false, true })
                    foreach (int next in new[] { 144, 168, 192, 96, 144, 192, 144 })
                    {
                        var where = points + "pt @" + next * 100 / 96 + "%" + (fontsToo ? " (fonts scaled)" : "");
                        MoveToMonitor(f, ref dpi, next, fontsToo);
                        Fits(f, where + " right after the DPI change");
                        rig.Step();
                        Fits(f, where + " next tick");
                    }
                    rig.Host.Prefs.Settings.Set("screen.chatShape", "card");   // a style change rebuilds the fonts at this scale
                    rig.Step();
                    Fits(f, points + "pt @" + dpi * 100 / 96 + "% after a style change");
                    rig.Host.Prefs.Settings.Set("screen.chatShape", "bubble");
                }
                f.DpiOverride = null;
            }
        }
    }
}
