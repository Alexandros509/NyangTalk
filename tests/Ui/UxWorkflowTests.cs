using System;
using System.Drawing;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Adapters.Storage;
using NyangTalk.App;
using NyangTalk.Application;
using NyangTalk.Domain.Sending;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class UxWorkflowTests
    {
        public sealed class SafeGame : IGameControl
        {
            public bool Running = true; public int Opens, Closes;
            public bool IsRunning { get { return Running; } }
            public bool RequestClose(TimeSpan wait, out string why) { Closes++; Running = false; why = null; return true; }
            public bool LaunchViaSteam(out string why) { Opens++; Running = true; why = null; return true; }
            public bool InstallElevated(string folder, out string why) { why = "fixture refuses elevation"; return false; }
        }
        private static SafeGame Prepare(UiRig rig)
        {
            var game = new SafeGame(); Shell.Link.Game = game; Shell.Link.UpdateHttp = new FakeHttp();
            Shell.Link.Schedule = new UpdateSchedule(DateTime.UtcNow.AddDays(1)); return game;
        }
        [Test("UX,drafts,context")]
        public static void DraftsStayWithTheirRoomThroughSwitchArchiveAndRestart()
        {
            string dir, first;
            using (var rig = new UiRig("room-drafts", 0))
            {
                Prepare(rig); dir = rig.Dir; first = rig.Game.LobbyId;
                rig.Form.Input.Text = "A에서 쓰던 글\r\n원문";
                rig.Game.LobbyId = "room-b"; rig.Game.LobbyName = "B"; rig.Step();
                A.Eq("", rig.Form.Input.Text, "old text is not ready to send in another room");
                rig.Form.Input.Text = "B에서 쓰던 글";
                rig.Host.Chat.OpenArchived(first, "A"); A.Eq("", rig.Form.Input.Text, "archive does not display an unrelated composer draft");
                rig.Host.Chat.CloseArchived(); A.Eq("B에서 쓰던 글", rig.Form.Input.Text, "archive return restores the correct draft");
                rig.Form.SaveDraft();
                rig.Game.LobbyId = first; rig.Step(); A.Eq("A에서 쓰던 글\r\n원문", rig.Form.Input.Text, "return to A restores exact original text");
                rig.Form.SaveDraft();
            }
            using (var next = new UiRig("room-drafts-restart", 0, dir))
            {
                Prepare(next); next.Form.RestoreDraft(); A.Eq("A에서 쓰던 글\r\n원문", next.Form.Input.Text, "same room survives app restart");
                next.Game.LobbyId = "room-b"; next.Step(); A.Eq("B에서 쓰던 글", next.Form.Input.Text, "other room also survives restart");
            }
        }
        [Test("UX,drafts,migration")]
        public static void AnUnownedLegacyDraftRequiresExplicitRecoveryAndNeverOverwritesNewText()
        {
            var dir = Ctx.NewDir("legacy-draft-ux"); var docs = new JsonDocumentStore(Path.Combine(dir, "data"));
            docs.Save("draft", new Dictionary<string, object> { { "text", "출처가 없는 이전 글" } });
            using (var rig = new UiRig("legacy-draft", 0, dir))
            {
                Prepare(rig); rig.Form.RestoreDraft(); A.Eq("", rig.Form.Input.Text, "legacy text is not guessed into the current lobby");
                string copied = null; rig.Form.DraftCopier = text => copied = text;
                rig.Form.Input.Text = "새 글"; rig.Form.RecoverPreviousDraft(); A.Eq("새 글", rig.Form.Input.Text, "new draft intact"); A.Eq("출처가 없는 이전 글", copied, "explicit recovery copies when a newer draft exists");
                rig.Form.Input.Text = ""; rig.Form.RecoverPreviousDraft(); A.Eq("출처가 없는 이전 글", rig.Form.Input.Text, "empty composer can explicitly recover");
                A.True(File.ReadAllText(Path.Combine(dir, "data", "draft.json")).Contains("출처가 없는 이전 글"), "legacy source file retained for rollback");
            }
        }
        [Test("UX,retry,context")]
        public static void OldFailuresCannotAppearOrRetryIntoAnotherRoomAndRestoreToTheirOriginalDraft()
        {
            using (var rig = new UiRig("old-failure-ux", 0))
            {
                Prepare(rig); string first = rig.Game.LobbyId;
                rig.Host.Chat.Send("A에만 보낼 글"); var message = rig.Host.Chat.Outbox.Pending.Single();
                rig.Game.RejectNext = true; rig.Step();
                rig.Game.LobbyId = "room-b"; rig.Step(); rig.Form.RefreshChat();
                A.Eq(SendBlock.WrongLobby, rig.Host.Chat.Retry(message.RequestId), "retry does not silently change the destination");
                A.Eq(0, Directory.GetFiles(Path.Combine(rig.Dir, "exchange", Exchange.OutboxDir), "*.json").Length, "cross-room retry published nothing");
                A.False(rig.Form.Chat.Rows.Any(row => row.Outgoing != null && row.Outgoing.RequestId == message.RequestId), "old failure is absent from new live room");
                A.True(rig.Host.Chat.ListArchivedRooms().Any(r => r.LobbyId == first), "failed-only room stays reachable");
                rig.Host.Chat.OpenArchived(first, "A"); rig.Form.RefreshChat();
                var old = rig.Form.Chat.Rows.Single(row => row.Outgoing != null && row.Outgoing.RequestId == message.RequestId);
                A.False(old.Parts.Any(p => p.Action == "retry"), "archive does not offer sending into the current live room");
                rig.Form.RestoreOutgoing(message.RequestId); rig.Host.Chat.CloseArchived();
                A.Eq("", rig.Form.Input.Text, "restoring old text does not fill the new room");
                rig.Game.LobbyId = first; rig.Step(); A.Eq("A에만 보낼 글", rig.Form.Input.Text, "original room owns recovered text");
            }
        }
        [Test("UX,lobby,flow")]
        public static void LobbyLookupConfirmationJoinAndLeaveUseActualGameState()
        {
            using (var rig = new UiRig("lobby-flow-ux", 0))
            {
                var game = Prepare(rig); rig.Form.OpenLobbyActions(false); var panel = rig.Form.LobbyWindow;
                panel.CodeBox.Text = "  ROOMB  "; panel.ActivatePrimary();
                A.Eq(LobbyActionPhase.Resolving, rig.Host.Lobby.Phase, "read-only lookup begins");
                A.Eq(0, rig.Game.LobbyMutations.Count, "code input and lookup do not leave the current lobby");
                rig.Step(); A.Eq(LobbyActionPhase.ConfirmJoin, rig.Host.Lobby.Phase, "destination is shown before changing rooms");
                panel.ActivatePrimary(); panel.ActivatePrimary(); A.Eq(LobbyActionPhase.Joining, rig.Host.Lobby.Phase, "duplicate click cannot queue another command");
                rig.Step(); A.Eq(LobbyActionPhase.Joining, rig.Host.Lobby.Phase, "receipt alone with old status is not final success");
                rig.Step(); A.Eq(LobbyActionPhase.Joined, rig.Host.Lobby.Phase, "matching actual room completes entry");
                A.Eq(1, rig.Game.LobbyMutations.Count(s => s.StartsWith("join:")), "one native join");
                rig.Form.OpenLobbyActions(true); A.Eq(LobbyActionPhase.ConfirmLeave, rig.Host.Lobby.Phase, "leaving has one inline confirmation");
                rig.Form.LobbyWindow.ActivatePrimary(); rig.Step(); rig.Step(); A.Eq(LobbyActionPhase.Left, rig.Host.Lobby.Phase, "leave completion follows actual outside state");
                A.Eq(0, game.Opens, "already running game was never launched by the fixture");
            }
        }
        [Test("UX,lobby,offline")]
        public static void GameLaunchRequiresTheExplicitButtonAndOldComponentsGiveAnActionableReason()
        {
            using (var rig = new UiRig("lobby-launch-ux", 0))
            {
                var game = Prepare(rig); game.Running = false; rig.Form.OpenLobbyActions(false); var panel = rig.Form.LobbyWindow;
                panel.CodeBox.Text = "ROOMB"; rig.Step(); A.Eq(0, game.Opens, "typing or polling never starts the game");
                panel.ActivatePrimary(); A.Eq(1, game.Opens, "explicit open-and-join starts it once");
                rig.Step(); rig.Step(); A.Eq(LobbyActionPhase.ConfirmJoin, rig.Host.Lobby.Phase, "fresh ready connection resumes lookup");
                rig.Host.Lobby.CancelPreview(); rig.Game.LobbyProtocol = 0; rig.Step(); panel.ActivatePrimary();
                A.Eq("component-update", rig.Host.Lobby.Reason, "old component is diagnosed directly");
                A.Eq(rig.Host.Prefs.L("flow.setup"), panel.Primary.Text, "primary action leads to connection setup instead of a grey unexplained button");
                var statusFile = Path.Combine(rig.Dir, "exchange", Exchange.StatusFile);
                var old = Json.Obj(Json.Parse(File.ReadAllText(statusFile))); old["request_version"] = 1L; File.WriteAllText(statusFile, Json.Write(old));
                rig.Form.Tick(); Shell.Link.UpdateNotices(); rig.Form.UpdateComposerState();
                A.Eq(rig.Host.Prefs.L("send.blocked.ComponentUpdate"), rig.Form.HintLabel.Text, "composer explains the old send protocol");
                A.Eq(rig.Host.Prefs.L("flow.setup"), rig.Form.Notices.Get(NoticeKind.Connection).ActionText, "connected old component has a direct update action");
            }
        }
        [Test("UX,lobby,failure")]
        public static void FailedJoinShowsTheActualOutsideStateAndNeverAutomaticallyReturnsOrRetries()
        {
            using (var rig = new UiRig("lobby-reject-ux", 0))
            {
                Prepare(rig); rig.Form.OpenLobbyActions(false); var panel = rig.Form.LobbyWindow; panel.CodeBox.Text = "ROOMB";
                panel.ActivatePrimary(); rig.Step(); rig.Game.JoinFailure = "entry-denied"; panel.ActivatePrimary(); rig.Step(); rig.Step();
                A.Eq(LobbyActionPhase.Failed, rig.Host.Lobby.Phase, "native refusal remains a failure");
                A.True(rig.Game.LobbyId == null, "fixture lost old room before server refused new room");
                A.Eq(rig.Host.Prefs.L("lobby.outside"), panel.Actual.Text, "UI tells the actual current state");
                for (int i = 0; i < 5; i++) rig.Step();
                A.Eq(1, rig.Game.LobbyMutations.Count(s => s.StartsWith("join:")), "no automatic repeated join or return to prior room");
            }
        }

        [Test("UX,lobby,late-result")]
        public static void LateResultsCannotMoveANewerRoomOrResendAnUnknownRequest()
        {
            using (var rig = new UiRig("lobby-late-ux", 0))
            {
                Prepare(rig); rig.Game.DeferLobbyResults = true; rig.Form.OpenLobbyActions(false);
                var panel = rig.Form.LobbyWindow; panel.CodeBox.Text = "ROOMB"; panel.ActivatePrimary(); rig.Step();
                rig.Game.LobbyId = "external-room"; rig.Step(); rig.Game.FlushLobbyResults(); rig.Step();
                A.Eq("room-changed", rig.Host.Lobby.Reason, "late resolution checks original room again");
                A.Eq(0, rig.Game.LobbyMutations.Count, "stale lookup has no mutation");
                rig.Game.DeferLobbyResults = false; rig.Form.OpenLobbyActions(false); panel.ActivatePrimary(); rig.Step();
                rig.Game.DeferLobbyResults = true; panel.ActivatePrimary(); rig.Step(); rig.Step(36);
                A.Eq(LobbyActionPhase.Unknown, rig.Host.Lobby.Phase, "missing completion is not reported as failure or success");
                int mutations = rig.Game.LobbyMutations.Count;
                rig.Game.FlushLobbyResults(); rig.Step();
                A.Eq(LobbyActionPhase.Joined, rig.Host.Lobby.Phase, "fresh actual target reconciles an unknown outcome");
                A.Eq(mutations, rig.Game.LobbyMutations.Count, "late result never sends another join");
                rig.Form.OpenLobbyActions(false); A.Eq(LobbyActionPhase.Idle, rig.Host.Lobby.Phase, "another explicit join starts a new preview");
            }
        }

        [Test("UX,operation,close")]
        public static void FileWorkSurvivesSettingsCloseAndDefersMainCloseUntilItsSafeEnd()
        {
            using (var rig = new UiRig("work-close-ux", 0))
            {
                Prepare(rig);
                A.True(rig.Form.Work.Begin("work.installing", true), "first operation owns shared gate");
                A.False(rig.Form.Work.Begin("work.parking", true), "second entry point is refused");
                using (var settings = SettingsWindowTests.Open(rig)) { settings.Close(); }
                rig.Form.RefreshWorkStatus();
                A.True(rig.Form.Work.Active, "settings close does not end file work");
                A.True(rig.Form.Notices.Get(NoticeKind.Operation).Text.Contains(rig.Host.Prefs.L("work.installing")), "main shows stage");
                rig.Form.Close(); A.False(rig.Form.IsDisposed, "main cannot close in file mutation"); A.True(rig.Form.Work.Closing, "exit is reserved");
                rig.Form.FinishWork("done"); rig.Form.Tick(); System.Windows.Forms.Application.DoEvents();
                A.True(rig.Form.IsDisposed, "main closes at safe completion");
            }
        }

        [Test("UX,lobby,layout,translations")]
        public static void LobbyActionsFitNarrowWindowsAndLargeFontsInAllThreeLanguages()
        {
            using (var rig = new UiRig("lobby-layout-ux", 0))
            {
                Prepare(rig);
                foreach (var lang in new[] { "ko", "en", "ja" })
                foreach (var size in new[] { 8f, 12f, 16f })
                {
                    rig.Host.Prefs.Settings.Set("ui.language", lang);
                    rig.Form.Font = new Font("Malgun Gothic", size); rig.Form.OpenLobbyActions(false);
                    var panel = rig.Form.LobbyWindow; panel.ClientSize = new Size(300, 220); panel.CodeBox.Text = "ROOMB";
                    panel.ActivatePrimary(); rig.Step(); panel.RefreshState();
                    foreach (var label in new[] { panel.Help, panel.Status, panel.Actual })
                    {
                        var measured = System.Windows.Forms.TextRenderer.MeasureText(label.Text, panel.Font, new Size(label.Width, int.MaxValue), System.Windows.Forms.TextFormatFlags.WordBreak);
                        A.True(measured.Height <= label.Height, lang + " labels wrap at " + size);
                        A.True(label.Right <= panel.Area.ContentWidth, "no horizontal clipping");
                    }
                    A.True(panel.Primary.Width > 0 && panel.Primary.Top > panel.Status.Bottom, "action remains below full reason");
                    panel.Area.EnsureVisible(panel.Primary);
                    var actionRect = panel.Area.RectangleToClient(panel.Primary.RectangleToScreen(panel.Primary.ClientRectangle));
                    A.True(panel.Area.ClientRectangle.Contains(actionRect), "full primary action is reachable after scrolling: " + actionRect);
                    rig.Host.Lobby.CancelPreview(); panel.Close();
                }
            }
        }
    }
}
