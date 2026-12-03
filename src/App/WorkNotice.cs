using System;
using System.Windows.Forms;
using NyangTalk.App.Platform;

namespace NyangTalk.App
{
    public sealed partial class MainForm
    {
        public readonly UiWork Work = new UiWork();
        private DateTime _workResultUntil;
        private bool _closePosted;
        private string _activeWorkKey;
        private bool _closeAfterLobby;
        public void RefreshWorkStatus() { UpdateWorkNotice(); UpdateComposerState(); }
        public string WorkText
        {
            get
            {
                if (!Work.Active) return "";
                var text = L(Work.Stage ?? "work.checking");
                if (Work.Bytes > 0) text += Work.Total > 0 ? string.Format(" · {0:N0} / {1:N0} KB", Work.Bytes / 1024, Work.Total / 1024) : string.Format(" · {0:N0} KB", Work.Bytes / 1024);
                return text + (Work.Closing ? " · " + L("work.closeWhenSafe") : "");
            }
        }
        public void FinishWork(string text, string details = null)
        {
            Work.End(); UpdateComposerState(); _workResultUntil = _host.Clock.UtcNow.AddSeconds(15);
            Notices.Set(new NoticeEntry { Key = "work-result:" + _workResultUntil.Ticks, Kind = NoticeKind.Operation, Text = text, Details = details });
        }
        private void UpdateWorkNotice()
        {
            if (Work.Active)
            {
                _activeWorkKey = "work-active:" + Work.Generation;
                Notices.Set(new NoticeEntry { Key = _activeWorkKey, Kind = NoticeKind.Operation, Text = WorkText,
                    ActionText = Work.CanCancel ? L("work.cancel") : null, Action = Work.Cancel });
            }
            else
            {
                Notices.ClearKey(_activeWorkKey); _activeWorkKey = null;
                if (_host.Clock.UtcNow > _workResultUntil)
                { var entry = Notices.Get(NoticeKind.Operation); if (entry != null && entry.Key.StartsWith("work-result:", StringComparison.Ordinal)) Notices.Clear(NoticeKind.Operation); }
                if ((Work.Closing || (_closeAfterLobby && !_host.Lobby.Busy)) && !_closePosted && IsHandleCreated && !IsDisposed) { _closePosted = true; BeginInvoke((Action)Close); }
            }
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (Work.Active && e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing)
            { Work.RequestClose(); e.Cancel = true; UpdateWorkNotice(); }
            if (_host.Lobby.ChangingRoom && e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing)
            { _closeAfterLobby = true; e.Cancel = true; UpdateLobbyNotice(); }
            if (_host.Lobby.Phase == NyangTalk.Application.LobbyActionPhase.StartingGame) _host.Lobby.CancelPreview();
            base.OnFormClosing(e);
        }
    }
}
