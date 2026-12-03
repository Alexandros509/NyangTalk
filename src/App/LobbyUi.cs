using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using NyangTalk.App.Rendering;
using NyangTalk.Application;

namespace NyangTalk.App
{
    public sealed partial class MainForm
    {
        public LinkServices Connection;
        public LobbyForm LobbyWindow { get; private set; }
        private DateTime _lobbyNoticeUntil;
        private string _lobbyOriginView;
        private bool _lobbyOriginArchived;
        private void InitializeLobbyUi()
        {
            RoomTitle.LinkBehavior = CurrentHeader.LinkBehavior = LinkBehavior.HoverUnderline;
            RoomTitle.TabStop = CurrentHeader.TabStop = true;
            RoomTitle.AccessibleName = CurrentHeader.AccessibleName = L("lobby.menu");
            RoomTitle.LinkClicked += (s, e) => OpenLobbyMenu(RoomTitle);
            CurrentHeader.LinkClicked += (s, e) => OpenLobbyMenu(CurrentHeader);
            Tips.Set(RoomTitle, L("lobby.menu")); Tips.Set(CurrentHeader, L("lobby.menu"));
            _host.Lobby.Changed += LobbyUiChanged;
            Disposed += (s, e) => _host.Lobby.Changed -= LobbyUiChanged;
        }
        private void ApplyLobbyLinkStyle()
        {
            var color = RoomTitle.ForeColor;
            RoomTitle.LinkColor = RoomTitle.ActiveLinkColor = RoomTitle.VisitedLinkColor = color;
            CurrentHeader.LinkColor = CurrentHeader.ActiveLinkColor = CurrentHeader.VisitedLinkColor = CurrentHeader.ForeColor;
            if (!_chat.IsArchivedView && (_chat.Status == null || _chat.Status.Lobby == null)) RoomTitle.Text = L("lobby.joinCode");
        }
        private void OpenLobbyMenu(Control anchor)
        {
            if (_chat.Status == null || _chat.Status.Lobby == null) { OpenLobbyActions(false); return; }
            var menu = new ContextMenuStrip();
            menu.Items.Add(_chat.Status.Lobby.Name ?? L("lobby.current"), null, (s, e) => { if (_chat.IsArchivedView) _chat.CloseArchived(); });
            menu.Items.Add(L("lobby.other"), null, (s, e) => OpenLobbyActions(false));
            menu.Items.Add(L("lobby.leave"), null, (s, e) => OpenLobbyActions(true));
            if (!string.IsNullOrEmpty(RecoveredDraft)) menu.Items.Add(L("draft.recovered"), null, (s, e) => RecoverPreviousDraft());
            menu.Closed += (s, e) => menu.Dispose();
            menu.BackColor = CurrentStyle == null ? BackColor : RenderStyle.C(CurrentStyle.Theme.Panel);
            menu.ForeColor = ForeColor; menu.Font = Font; menu.Show(anchor, new Point(0, anchor.Height));
        }
        public void OpenLobbyActions(bool leave, bool resume = false)
        {
            _lobbyOriginView = _chat.ViewLobbyId; _lobbyOriginArchived = _chat.IsArchivedView;
            if (leave) _host.Lobby.PreviewLeave(_chat.Status);
            else if (!resume && !_host.Lobby.Busy) _host.Lobby.CancelPreview();
            if (LobbyWindow == null || LobbyWindow.IsDisposed) LobbyWindow = new LobbyForm(_host, this);
            Placement.Beside(LobbyWindow, this); if (!LobbyWindow.Visible) LobbyWindow.Show(this); LobbyWindow.Activate(); LobbyWindow.RefreshState();
        }
        private void LobbyUiChanged()
        {
            if (IsDisposed) return;
            if (_host.Lobby.Phase == LobbyActionPhase.Joined && _lobbyOriginArchived && _chat.IsArchivedView && _chat.ViewLobbyId == _lobbyOriginView) _chat.CloseArchived();
            _lobbyNoticeUntil = _host.Clock.UtcNow.AddSeconds(15);
            if (LobbyWindow != null && !LobbyWindow.IsDisposed) LobbyWindow.RefreshState();
            UpdateComposerState(); UpdateLobbyNotice();
        }
        private void PollLobbyState()
        {
            var results = BackgroundIoEnabled ? _chat.PreparedLobbyResults.ToList() : _host.Exchange.ReadLobbyResults();
            if (BackgroundIoEnabled) _chat.PreparedLobbyResults.Clear();
            _host.Lobby.Observe(_chat.Status, _chat.Link, results);
            if (LobbyWindow != null && !LobbyWindow.IsDisposed) LobbyWindow.RefreshState();
            UpdateLobbyNotice();
        }
        private void UpdateLobbyNotice()
        {
            var state = _host.Lobby;
            if (state.Phase == LobbyActionPhase.Idle || (!state.Busy && _host.Clock.UtcNow > _lobbyNoticeUntil)) { Notices.Clear(NoticeKind.LobbyAction); return; }
            Notices.Set(new NoticeEntry { Key = "lobby-action:" + state.RequestId + ":" + state.Phase + ":" + state.Reason, Kind = NoticeKind.LobbyAction,
                Text = LobbyForm.StateText(_host) + (_closeAfterLobby ? " · " + L("work.closeWhenSafe") : ""), ActionText = state.Busy ? null : L("lobby.show"),
                Action = () => OpenLobbyActions(false, true), Details = state.Detail });
        }
    }
}
