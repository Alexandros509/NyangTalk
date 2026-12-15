using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using NyangTalk.App.Controls;
using NyangTalk.Application;
using NyangTalk.Domain.Conversation;
using NyangTalk.Domain.Preferences;

namespace NyangTalk.Tests
{
    public static class NotificationSettingsTests
    {
        [Test("70-3,notify")]
        public static void NotificationContentFiltersFlashesAndBadgesWithoutChangingFocusRules()
        {
            var text = Fake.Text("other", "hello", 0);
            var emote = Fake.Emote("other", "heart", 1);
            var other = Fake.Text("other", "future message kind", 2); other.Kind = MessageKind.Other;
            foreach (NotifyContent content in Enum.GetValues(typeof(NotifyContent)))
            foreach (NotifyMode mode in Enum.GetValues(typeof(NotifyMode)))
            foreach (var m in new[] { text, emote, other })
            {
                bool selected = m.IsEmote ? content != NotifyContent.Text : content != NotifyContent.Emote;
                var tracker = new UnreadTracker { Mode = mode, Content = content };
                tracker.OnMessage(m, false, false, true);
                A.Eq(selected && mode != NotifyMode.Off, tracker.Flashing, "background flash for " + content + "/" + mode + "/" + m.Kind);
                A.Eq(selected && mode == NotifyMode.FlashAndBadge ? 1 : 0, tracker.Unread, "same filter for badge");
                tracker.OnActivated(true);
                tracker.OnMessage(m, false, true, true);
                A.False(tracker.Flashing, "focused at bottom never flashes");
                A.Eq(0, tracker.Unread, "focused at bottom already read");
                tracker.OnMessage(m, false, true, false);
                A.False(tracker.Flashing, "reading older messages never flashes");
                A.Eq(selected && mode == NotifyMode.FlashAndBadge ? 1 : 0, tracker.Unread, "badge while reading above respects the filter");
                tracker.OnScrolled(true, true);
                A.Eq(0, tracker.Unread, "returning to bottom clears badge");
            }
            foreach (NotifyContent content in Enum.GetValues(typeof(NotifyContent)))
            {
                var tracker = new UnreadTracker { Content = content };
                tracker.OnMessage(Fake.Text("me", "mine", 0, true), false, false, false);
                tracker.OnMessage(Fake.Emote("me", "heart", 0, true), false, false, false);
                tracker.OnMessage(Fake.Text("other", "Meow Meow", 0), false, false, false);
                tracker.OnMessage(text, true, false, false);
                tracker.OnMessage(emote, true, false, false);
                A.False(tracker.Flashing, "mine, meows and initial history never flash");
                A.Eq(0, tracker.Unread, "excluded messages never count");
            }
        }

        [Test("70-3,90-1,notify")]
        public static void NotificationPreferencesPersistAndApplyBeforeReceivingWithoutAMainWindow()
        {
            var r = new Rig("notification-persistence");
            A.Eq("both", r.Prefs.Settings.Get("notify.content"), "existing settings keep both kinds by default");
            r.Prefs.Settings.Set("notify.content", "text");
            r.Prefs.Settings.Set("notify.mode", "off");
            var loaded = new PreferencesService(r.Docs); loaded.Load();
            var chat = new ChatService(r.Exchange, r.History, r.Clock, new EventBus(), loaded, r.Docs);
            A.Eq(NotifyMode.Off, chat.Unread.Mode, "stored off mode applies before first poll");
            A.Eq(NotifyContent.Text, chat.Unread.Content, "stored selection applies before first poll");
            chat.WindowActive = false;
            r.Game.Say(1, "initial text", r.Clock.Now);
            r.Game.Say(1, "initial emote", r.Clock.Now, "emote", "heart");
            r.GameTick(); chat.Poll();
            loaded.Settings.Set("notify.mode", "flashBadge");
            A.Eq(0, chat.Unread.Unread, "initial history stays silent");
            r.Game.Say(1, "emote", r.Clock.Now, "emote", "heart");
            r.GameTick(); chat.Poll();
            A.False(chat.Unread.Flashing, "unselected incoming emote is silent");
            r.Game.Say(1, "new text", r.Clock.Now);
            r.GameTick(); chat.Poll();
            A.Eq(1, chat.Unread.Unread, "selected text notifies without a UI tick");
            chat.Unread.OnActivated(true);
            var editor = new PreferencesService(r.Docs); editor.Load();
            editor.Settings.Set("notify.content", "emote"); // another editor writes the document
            A.True(loaded.ReloadSettings(), "reload saved preferences");
            A.Eq(NotifyContent.Emote, chat.Unread.Content, "reload applies the target immediately");
            r.Game.Say(1, "silent text", r.Clock.Now);
            r.GameTick(); chat.Poll();
            A.Eq(0, chat.Unread.Unread, "text is now silent");
            r.Game.Say(1, "selected emote", r.Clock.Now, "emote", "heart");
            r.GameTick(); chat.Poll();
            A.True(chat.Unread.Flashing, "selected emote flashes");
            A.Eq(1, chat.Unread.Unread, "selected emote counts");
            A.Eq(6, chat.Messages.Count, "notification filtering does not hide any messages");
        }

        private static void Down(ThemedChoice choice)
        {
            typeof(ThemedChoice).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(choice, new object[] { new KeyEventArgs(Keys.Down) });
        }

        private static void BackgroundStep(UiRig rig)
        {
            rig.Clock.Now = rig.Clock.Now.AddSeconds(1);
            rig.Game.WriteStatus(rig.Clock.Now);
            rig.Game.WriteParticipants();
            rig.Game.ProcessOutbox(rig.Clock.Now);
            // The ordinary rig.Step pumps global OS activation events after polling, which may
            // legitimately mark a message as read. Keep this background scenario explicit.
            rig.Host.Chat.WindowActive = false;
            rig.Form.Tick();
        }

        [Test("70-3,90-1,settings,notify")]
        public static void NotificationTargetEditorControlsActualBackgroundAlertsAndKeepsItsChoiceWhenOff()
        {
            using (var rig = new UiRig("notification-target", 0))
            using (var settings = SettingsWindowTests.Open(rig))
            {
                settings.ShowCategory("notify");
                var target = (ThemedChoice)settings.Editor("notify.content");
                A.Eq("대화 + 이모티콘", target.SelectedText, "default shown in actual editor");
                Down(target);
                A.Eq("text", rig.Host.Prefs.Settings.Get("notify.content"), "keyboard choice is saved");
                int badge = -1; bool flash = false;
                rig.Form.SetTaskbarBadge = (h, n) => badge = n;
                rig.Form.FlashTaskbar = (h, on) => flash = on;
                rig.Game.Say(1, "heart", rig.Clock.Now, "emote", "heart"); BackgroundStep(rig);
                A.False(flash, "background emote is silent in text-only mode");
                A.Eq(0, badge, "no emote badge");
                rig.Game.Say(1, "hello", rig.Clock.Now); BackgroundStep(rig);
                A.True(flash, "background text flashes"); A.Eq(1, badge, "background text badge");
                rig.Host.Chat.Unread.OnActivated(true);
                Down(target);
                A.Eq("emote", rig.Host.Prefs.Settings.Get("notify.content"), "emote-only selection");
                rig.Game.Say(1, "quiet text", rig.Clock.Now); BackgroundStep(rig);
                A.False(flash, "background text is now silent"); A.Eq(0, badge, "no text badge");
                rig.Game.Say(1, "star", rig.Clock.Now, "emote", "star"); BackgroundStep(rig);
                A.True(flash, "background emote flashes"); A.Eq(1, badge, "background emote badge");
                typeof(Form).GetMethod("OnActivated", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(rig.Form, new object[] { EventArgs.Empty });
                A.True(rig.Host.Chat.WindowActive, "activation event updates the real focus state");
                A.False(flash, "activation stops taskbar flashing");
                typeof(Form).GetMethod("OnDeactivate", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(rig.Form, new object[] { EventArgs.Empty });
                A.False(rig.Host.Chat.WindowActive, "deactivation event restores background state");
                rig.Host.Prefs.Settings.Set("notify.mode", "off");
                A.False(target.Enabled, "target disabled while notifications are off");
                A.Eq("emote", rig.Host.Prefs.Settings.Get("notify.content"), "off preserves target");
                rig.Host.Prefs.Settings.Set("notify.mode", "flash");
                A.True(target.Enabled, "target enabled again");
                A.Eq("emote", rig.Host.Prefs.Settings.Get("notify.content"), "previous target restored");
            }
        }

        [Test("90-1,settings,notify")]
        public static void NotificationTargetIsLocalizedAndReachableAtLargeFontInAShortSettingsWindow()
        {
            using (var rig = new UiRig("notification-localized", 0))
            using (var settings = SettingsWindowTests.Open(rig, 560, 420))
            {
                rig.Host.Prefs.Settings.Set("screen.fontSize", 16);
                foreach (var lang in Strings.Languages)
                {
                    rig.Host.Prefs.Settings.Set("ui.language", lang);
                    settings.RebuildNow(); settings.ShowCategory("notify");
                    var target = (ThemedChoice)settings.Editor("notify.content");
                    var expected = Settings.Def("notify.content").Choices.Select(v => Strings.ValueLabel("notify.content", v, lang));
                    A.Eq(string.Join("|", expected), string.Join("|", target.Items), "localized choices: " + lang);
                    settings.Area.EnsureVisible(target);
                    var rect = new Rectangle(target.PointToScreen(Point.Empty), target.Size);
                    var viewport = settings.Area.RectangleToScreen(settings.Area.ClientRectangle);
                    A.True(rect.Top >= viewport.Top && rect.Bottom <= viewport.Bottom, "target reachable: " + lang);
                    A.Eq(rig.Host.Prefs.L("tip.notify.content"), settings.Tips.Get(target), "target explains what is filtered");
                }
            }
        }
    }
}
