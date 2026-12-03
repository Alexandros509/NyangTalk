using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using NyangTalk.App.Rendering;

namespace NyangTalk.Tests
{
    public static class ChatSelectionTests
    {
        private static Point Bubble(UiRig rig)
        {
            var chat = rig.Form.Chat;
            int index = chat.Rows.ToList().FindIndex(r => r.Kind == RowKind.Emote);
            var part = chat.Rows[index].Parts.First(p => p.Kind == PartKind.Bubble);
            return new Point(part.Rect.Left + 2, chat.RowTop(index) - chat.ScrollOffset + part.Rect.Top + 2);
        }

        [Test("50-1,selection")]
        public static void MessageSelectionTogglesOffAndBlankOrOutsideClicksReleaseAllEmphasis()
        {
            using (var rig = new UiRig("selection-release", 0))
            {
                rig.Game.Say(1, "emote", rig.Clock.Now, "emote", "491"); rig.Step();
                var chat = rig.Form.Chat; var point = Bubble(rig);
                chat.PointerDown(point, MouseButtons.Left); chat.PointerUp();
                A.True(chat.SelectedKey != null, "first click selects the emote bubble");
                chat.PointerDown(point, MouseButtons.Left); chat.PointerUp();
                A.Eq<string>(null, chat.SelectedKey, "same bubble clicked again releases emphasis");
                chat.PointerDown(point, MouseButtons.Left); chat.PointerUp();
                chat.PointerDown(new Point(chat.ClientSize.Width / 2, chat.ClientSize.Height - 5), MouseButtons.Left);
                A.Eq<string>(null, chat.SelectedKey, "blank chat area releases the row too");
                chat.PointerDown(point, MouseButtons.Left); chat.PointerUp();
                chat.ScrollToItemKey(chat.SelectedKey);
                var click = Message.Create(rig.Form.Input.Handle, 0x0201, IntPtr.Zero, IntPtr.Zero);
                A.False(rig.Form.PreFilterMessage(ref click), "outside click still reaches its destination");
                A.Eq<string>(null, chat.SelectedKey, "input box click clears the selected row");
                A.Eq<object>(null, chat.GetType().GetField("_highlightKey", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(chat), "search highlight clears as well");
            }
        }

        [Test("50-1,selection")]
        public static void ContextMenuClicksKeepSelectionButLeavingTheWindowReleasesIt()
        {
            using (var rig = new UiRig("selection-context", 0))
            using (var menu = new ContextMenuStrip())
            {
                rig.Game.Say(1, "emote", rig.Clock.Now, "emote", "491"); rig.Step();
                var chat = rig.Form.Chat; chat.PointerDown(Bubble(rig), MouseButtons.Left); chat.PointerUp();
                string key = chat.SelectedKey;
                var click = Message.Create(menu.Handle, 0x0201, IntPtr.Zero, IntPtr.Zero);
                rig.Form.PreFilterMessage(ref click);
                A.Eq(key, chat.SelectedKey, "copy/context menu can still use the selected message");
                typeof(Form).GetMethod("OnDeactivate", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(rig.Form, new object[] { EventArgs.Empty });
                A.Eq<string>(null, chat.SelectedKey, "clicking another window releases emphasis");
                A.False(chat.HasTextSelection, "no stale text selection after leaving the window");
            }
        }
    }
}
