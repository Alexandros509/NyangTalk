using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NyangTalk.Application;

namespace NyangTalk.App
{
    public sealed partial class MainForm
    {
        private readonly DraftBook _draftBook;
        private string _draftLobby;
        private bool _draftArchived, _switchingDraft;
        public Action<string> DraftCopier = text => Clipboard.SetText(text);

        private void InitializeDraftView()
        {
            _draftLobby = _chat.CurrentLobbyId; _draftArchived = _chat.IsArchivedView;
            Input.Text = _draftArchived ? "" : _draftBook.Get(_draftLobby);
            Input.TextChanged += (s, e) => { if (!_switchingDraft) UpdateRecoveredDraftNotice(); };
        }
        private void SwitchDraftView()
        {
            var lobby = _chat.CurrentLobbyId; bool archived = _chat.IsArchivedView;
            if (lobby == _draftLobby && archived == _draftArchived) return;
            if (!_draftArchived) _draftBook.Set(_draftLobby, Input.Text);
            if (!_draftBook.Save()) ShowNotice("draft-save", L("draft.saveFailed"));
            _switchingDraft = true;
            try { _draftLobby = lobby; _draftArchived = archived; Input.Text = archived ? "" : _draftBook.Get(lobby); Input.SelectionStart = Input.Text.Length; }
            finally { _switchingDraft = false; }
            _restoreDrafts.Clear(); _askResend.Clear(); UpdateRecoveredDraftNotice();
        }
        public string RecoveredDraft
        {
            get
            {
                if (!string.IsNullOrEmpty(_draftBook.Legacy)) return _draftBook.Legacy;
                var unassigned = _draftLobby == null ? null : _draftBook.Get(null);
                if (!string.IsNullOrEmpty(unassigned)) return unassigned;
                var old = _chat.Outbox.Pending.FirstOrDefault(p => p.LobbyId == null);
                return old == null ? null : old.Text;
            }
        }
        private void UpdateRecoveredDraftNotice()
        {
            if (_draftArchived || string.IsNullOrEmpty(RecoveredDraft)) { Notices.ClearKey("draft-previous"); return; }
            var other = Notices.Get(NoticeKind.Info);
            if (other != null && other.Key != "draft-previous") return;
            Notices.Set(new NoticeEntry { Key = "draft-previous", Kind = NoticeKind.Info, Text = L("draft.recovered"),
                ActionText = L(Input.Text.Length == 0 ? "send.restore" : "menu.copy"), Action = RecoverPreviousDraft });
        }
        public void RecoverPreviousDraft()
        {
            var text = RecoveredDraft; if (string.IsNullOrEmpty(text) || _draftArchived) return;
            if (Input.Text.Length > 0)
            {
                try { DraftCopier(text); ShowNotice("draft-copied", L("draft.copied")); }
                catch (ExternalException) { ShowNotice("draft-copy", L("draft.copyFailed")); }
                return;
            }
            bool legacy = !string.IsNullOrEmpty(_draftBook.Legacy);
            _switchingDraft = true;
            try
            {
                Input.Text = text; _draftBook.Set(_draftLobby, text);
                if (legacy) _draftBook.ClearLegacy(); else _draftBook.Set(null, "");
            }
            finally { _switchingDraft = false; }
            Notices.ClearKey("draft-previous"); SaveDraft(); Input.Focus();
        }
    }
}
