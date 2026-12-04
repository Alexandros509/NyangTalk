using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using NyangTalk.App;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    /// <summary>0.1.15: the app says when the running connector is older than the one it carries (95-SPEC 2.6 one line).</summary>
    public static class ConnectorNoticeTests
    {
        private static void Running(UiRig rig, string producer)
        {
            rig.Game.Producer = producer;
            rig.Step(); rig.Step();
            Shell.Link.UpdateNotices();
            System.Windows.Forms.Application.DoEvents();
        }

        private static NoticeEntry Line(UiRig rig)
        {
            var e = rig.Form.Notices.Current;
            return e != null && e.Key.StartsWith("link:connector-", StringComparison.Ordinal) ? e : null;
        }

        [Test("95-2.6,0.1.15-구성요소알림")]
        public static void OlderRunningConnectorShowsOneLineWithTheSetupButton()
        {
            using (var rig = new UiRig("connector-notice-older", 0))
            {
                Shell.Link.InstalledComponentVersion = () => "0.1.7";
                Shell.Link.IncludedComponentVersion = "0.1.9";
                Running(rig, "0.1.7");
                var e = Line(rig);
                A.True(e != null, "older running connector: the notice line says so");
                A.Eq(string.Format(rig.Host.Prefs.L("link.connectorUpdate"), "0.1.7", "0.1.9"), e.Text, "names both versions");
                A.Eq(rig.Host.Prefs.L("flow.setup"), e.ActionText, "one button: connection setup");
                A.True(rig.Form.NoticeBand.Visible && rig.Form.NoticeAction.Visible && rig.Form.NoticeAction.Text == e.ActionText, "shown with its button");
                A.Eq(NoticeKind.Connection, e.Kind, "above update and general notices");
                foreach (var chest in new[] { true, false })
                {
                    rig.Host.Prefs.Settings.Set("auto.chest", chest); rig.Host.Prefs.Settings.Set("auto.gifts", chest);
                    Shell.Link.UpdateNotices();
                    A.True(Line(rig) != null, "shown with chest automation " + (chest ? "on" : "off"));
                }

                rig.Form.Notices.Set(new NoticeEntry { Key = "general", Kind = NoticeKind.Info, Text = "general" });
                A.True(rig.Form.Notices.Current.Key.StartsWith("link:connector-"), "an ordinary notice waits behind it");

                // a status file without a version is not a working connection (GameLink.cs ExchangeCompatibility):
                // the connection notice with its own button takes the line instead
                Running(rig, null);
                A.True(rig.Host.Chat.Link != NyangTalk.Domain.GameLink.LinkState.Connected && Line(rig) == null
                    && rig.Form.Notices.Get(NoticeKind.Connection) != null, "no producer_version: the connection notice speaks (" + rig.Host.Chat.Link + ")");

                // installing: the running version is about to change
                Running(rig, "0.1.7");
                Shell.Link.Busy = true; Shell.Link.UpdateNotices();
                A.True(Line(rig) == null, "nothing while the connection setup runs");
                Shell.Link.Busy = false;
            }
        }

        [Test("95-2.6,0.1.15-구성요소알림")]
        public static void SameVersionOrUnknownGameShowsNothingAndInstalledFilesAskOnlyForARestart()
        {
            using (var rig = new UiRig("connector-notice-same", 0))
            {
                var clock = rig.Clock;
                Shell.Link.UtcNow = () => clock.Now;
                Shell.Link.InstalledComponentVersion = () => Exchange.ComponentVersion;
                Running(rig, Exchange.ComponentVersion);
                A.True(Line(rig) == null, "same version: no notice");
                Running(rig, "0.2.0");
                A.True(Line(rig) == null, "a newer running connector: no notice");

                // files updated, game still running the old connector: only the restart is missing
                Running(rig, "0.1.7");
                var e = Line(rig);
                A.True(e != null && e.Text == string.Format(rig.Host.Prefs.L("link.connectorRestart"), "0.1.7", Exchange.ComponentVersion), "restart text: " + (e == null ? "none" : e.Text));
                A.True(e.ActionText == null, "no install button when the files are current");

                // the game closed: the running version is unknown
                System.IO.File.Delete(System.IO.Path.Combine(rig.Dir, "exchange", Exchange.StatusFile));
                for (int i = 0; i < 4; i++) { rig.Clock.Now = rig.Clock.Now.AddSeconds(15); rig.Form.Tick(); }
                Shell.Link.UpdateNotices();
                A.True(Shell.Link.ConnectorUpdateNotice() == null && Line(rig) == null, "game gone (" + rig.Host.Chat.Link + "): no notice");
            }
        }

        [Test("95-2.6,0.1.15-구성요소알림")]
        public static void ClosingKeepsTheSamePairQuietUntilTheAppCarriesANewerConnector()
        {
            var root = Ctx.NewDir("connector-notice-close");
            using (var rig = new UiRig("connector-notice-close", 0, root))
            {
                Shell.Link.InstalledComponentVersion = () => "0.1.7";
                Shell.Link.IncludedComponentVersion = "0.1.9";
                Running(rig, "0.1.7");
                A.True(Line(rig) != null, "shown before closing");
                rig.Form.NoticeClose.PerformClick();
                Running(rig, "0.1.7");
                A.True(Line(rig) == null, "closed: not shown again for 0.1.7 → 0.1.9");
            }
            using (var restarted = new UiRig("connector-notice-close", 0, root))
            {
                Shell.Link.InstalledComponentVersion = () => "0.1.7";
                Shell.Link.IncludedComponentVersion = "0.1.9";
                Running(restarted, "0.1.7");
                A.True(Line(restarted) == null, "still closed after the app restarts");
                Shell.Link.IncludedComponentVersion = "0.1.10";
                Running(restarted, "0.1.7");
                var e = Line(restarted);
                A.True(e != null && e.Text.Contains("0.1.10"), "a newer connector in the app shows it again");
            }
        }

        [Test("95-2.6,0.1.15-구성요소알림,i18n")]
        public static void NoticeWrapsInNarrowWindowsInEveryLanguageAndSettingsShowBothVersions()
        {
            using (var rig = new UiRig("connector-notice-wrap", 0))
            {
                var f = rig.Form;
                Shell.Link.InstalledComponentVersion = () => "0.1.7";
                Shell.Link.IncludedComponentVersion = "0.1.9";
                foreach (var language in new[] { "ko", "en", "ja" })
                {
                    rig.Host.Prefs.Settings.Set("ui.language", language);
                    Running(rig, "0.1.7");
                    var e = Line(rig);
                    A.True(e != null && e.Text == string.Format(rig.Host.Prefs.L("link.connectorUpdate"), "0.1.7", "0.1.9"), language + ": text in this language");
                    foreach (int w in new[] { 300, 380, 510 })
                    {
                        f.MinimumSize = Size.Empty; f.ClientSize = new Size(w, 700); f.PerformLayout(); System.Windows.Forms.Application.DoEvents();
                        var label = f.NoticeLabel;
                        A.Eq(e.Text, label.Text, language + "/" + w + ": the whole sentence");
                        int need = TextRenderer.MeasureText(label.Text, label.Font, new Size(label.Width, int.MaxValue), TextFormatFlags.WordBreak).Height;
                        A.True(label.Height >= need, language + "/" + w + ": wrapped lines all visible (" + label.Height + " < " + need + ")");
                        A.True(label.Bottom <= f.NoticeBand.ClientSize.Height && f.NoticeAction.Bottom <= f.NoticeBand.ClientSize.Height, language + "/" + w + ": inside the line");
                        A.False(f.NoticeAction.Bounds.IntersectsWith(label.Bounds) || f.NoticeAction.Bounds.IntersectsWith(f.NoticeClose.Bounds), language + "/" + w + ": button does not cover the text");
                        int buttonNeed = TextRenderer.MeasureText(f.NoticeAction.Text, f.NoticeAction.Font).Width;
                        A.True(f.NoticeAction.Width >= buttonNeed, language + "/" + w + ": button label not cut");
                    }
                    using (var settings = SettingsWindowTests.Open(rig, 560, 420))
                    {
                        settings.ShowCategory("link");
                        var versions = settings.Area.Content.Controls.OfType<Label>().Single(l => l.Name == "connector-versions");
                        A.Eq(string.Format(rig.Host.Prefs.L("link.connectorVersions"), "0.1.7", "0.1.9"), versions.Text, language + ": installed and latest side by side");
                    }
                }
                Shell.Link.InstalledComponentVersion = () => null;
                A.Eq(string.Format(rig.Host.Prefs.L("link.connectorVersions"), rig.Host.Prefs.L("link.versionNone"), "0.1.9"), Shell.Link.ConnectorVersionsText(), "not installed");
            }
        }
    }
}
