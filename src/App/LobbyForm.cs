using System;
using System.Drawing;
using System.Windows.Forms;
using NyangTalk.App.Controls;
using NyangTalk.App.Rendering;
using NyangTalk.Application;

namespace NyangTalk.App
{
    public sealed class LobbyForm : Form
    {
        private readonly AppHost _host; private readonly MainForm _main;
        public readonly ScrollArea Area = new ScrollArea();
        public readonly Label Heading = new Label(), Help = new Label(), Status = new Label(), Actual = new Label();
        public readonly Composer CodeBox = new Composer();
        public readonly IconButton Primary = new IconButton(IconKind.None), Secondary = new IconButton(IconKind.None);
        private bool _rendering;
        public LobbyForm(AppHost host, MainForm main)
        {
            _host = host; _main = main; Owner = main; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(300, 220); ClientSize = new Size(410, 300); KeyPreview = true; Icon = main.Icon;
            Area.Dock = DockStyle.Fill; Controls.Add(Area);
            CodeBox.Multiline = false; CodeBox.Text = host.Lobby.Code;
            Area.Content.Controls.AddRange(new Control[] { Heading, Help, CodeBox, Status, Primary, Secondary, Actual });
            foreach (Control c in Area.Content.Controls) c.Enter += (s, e) => Area.EnsureVisible((Control)s);
            CodeBox.TextChanged += (s, e) => { if (!_rendering) host.Lobby.Code = CodeBox.Text; };
            CodeBox.SendRequested += ActivatePrimary;
            Primary.Click += (s, e) => ActivatePrimary();
            Secondary.Click += (s, e) => {
                if (host.Lobby.Phase == LobbyActionPhase.ConfirmJoin || host.Lobby.Phase == LobbyActionPhase.ConfirmLeave || host.Lobby.Phase == LobbyActionPhase.StartingGame) host.Lobby.CancelPreview();
                else Close();
            };
            host.Lobby.Changed += RefreshState; host.Prefs.Changed += RefreshState;
            Disposed += (s, e) => { host.Lobby.Changed -= RefreshState; host.Prefs.Changed -= RefreshState; };
            Area.Resize += (s, e) => LayoutContent();
            RefreshState();
        }
        private string L(string key) { return _host.Prefs.L(key); }
        public static string StateText(AppHost host)
        {
            var state = host.Lobby;
            if (state.Reason == "sending") return host.Prefs.L("lobby.reason.sending");
            if (state.Phase == LobbyActionPhase.Failed || state.Phase == LobbyActionPhase.Unknown)
            {
                var key = "lobby.reason." + (state.Reason ?? "failed");
                return host.Prefs.L(NyangTalk.Domain.Preferences.Strings.Table.ContainsKey(key) ? key : "lobby.reason.failed");
            }
            return host.Prefs.L("lobby.state." + state.Phase);
        }
        public void RefreshState()
        {
            if (IsDisposed) return; _rendering = true;
            try
            {
                Font = _main.Font; Text = L("lobby.menu"); Heading.Text = L("lobby.joinCode"); Help.Text = L("lobby.help");
                var state = _host.Lobby; var phase = state.Phase;
                if (CodeBox.Text != state.Code) CodeBox.Text = state.Code;
                CodeBox.ReadOnly = state.Busy || phase == LobbyActionPhase.ConfirmJoin || phase == LobbyActionPhase.ConfirmLeave;
                CodeBox.Visible = phase != LobbyActionPhase.ConfirmLeave && phase != LobbyActionPhase.Leaving;
                Status.Text = StateText(_host);
                if (phase == LobbyActionPhase.ConfirmJoin) Status.Text += "\n" + (state.TargetName ?? L("lobby.current")) + "\n" + L(_host.Chat.Status != null && _host.Chat.Status.Lobby != null ? "lobby.switchImpact" : "lobby.joinImpact");
                if (phase == LobbyActionPhase.ConfirmLeave) Status.Text += "\n" + (state.TargetName ?? "") + "\n" + L("lobby.leaveImpact");
                Primary.Enabled = !state.Busy && !_main.Work.Active;
                string action = phase == LobbyActionPhase.ConfirmJoin ? "lobby.join" : phase == LobbyActionPhase.ConfirmLeave ? "lobby.leave"
                    : phase == LobbyActionPhase.Joined || phase == LobbyActionPhase.Left ? "lobby.viewChat"
                    : state.Reason == "component-update" ? "flow.setup" : state.Reason == "unsupported" ? "flow.checkUpdate"
                    : _main.Connection != null && !_main.Connection.Game.IsRunning && _host.Demo == null ? "lobby.openAndJoin" : "lobby.lookup";
                Primary.Text = Primary.PillText = L(action); Primary.AccessibleName = Primary.Text;
                Secondary.Text = Secondary.PillText = L(phase == LobbyActionPhase.ConfirmJoin || phase == LobbyActionPhase.ConfirmLeave || phase == LobbyActionPhase.StartingGame ? "work.cancel" : "flow.close");
                Secondary.AccessibleName = Secondary.Text;
                CodeBox.AccessibleName = L("lobby.code");
                var actual = _host.Chat.Status == null ? null : _host.Chat.Status.Lobby;
                Actual.Text = actual == null ? L("lobby.outside") : string.Format(L("lobby.actual"), actual.Name ?? L("lobby.current"));
                var style = _main.CurrentStyle;
                if (style != null)
                {
                    var palette = Palette.From(style.Theme); Area.Pal = palette; BackColor = Area.Content.BackColor = palette.Back;
                    foreach (Control c in Area.Content.Controls) { c.Font = Font; c.BackColor = palette.Back; c.ForeColor = RenderStyle.C(style.Theme.Text); }
                    CodeBox.BackColor = RenderStyle.C(style.Theme.Panel);
                    foreach (var b in new[] { Primary, Secondary }) { b.Pill = true; b.PillFill = b.PillHover = b.PillDown = RenderStyle.C(style.Theme.OtherBubble); b.PillBorder = RenderStyle.C(style.Theme.Border); }
                }
                LayoutContent();
            }
            finally { _rendering = false; }
        }
        public void ActivatePrimary()
        {
            var state = _host.Lobby;
            if (state.Busy || _main.Work.Active) return;
            if (state.Phase == LobbyActionPhase.ConfirmJoin) { _main.SaveDraft(); state.ConfirmJoin(_host.Chat.Status, _host.Chat.Link, _host.Chat.Outbox.HasInFlight); return; }
            if (state.Phase == LobbyActionPhase.ConfirmLeave) { _main.SaveDraft(); state.ConfirmLeave(_host.Chat.Status, _host.Chat.Outbox.HasInFlight); return; }
            if (state.Phase == LobbyActionPhase.Joined || state.Phase == LobbyActionPhase.Left) { if (_host.Chat.IsArchivedView) _host.Chat.CloseArchived(); Close(); _main.Activate(); return; }
            if (state.Reason == "component-update") { if (_main.Connection != null) _main.Connection.OpenConnectionSetup(); return; }
            if (state.Reason == "unsupported") { if (_main.Connection != null) _main.OpenSettings("about"); return; }
            state.Code = CodeBox.Text;
            if (_main.Connection != null && !_main.Connection.Game.IsRunning && _host.Demo == null)
            {
                if (!NyangTalk.Shared.LobbyWire.ValidCode((state.Code ?? "").Trim())) { state.Resolve(null, _host.Chat.Link); return; }
                string why; state.StartingGame();
                if (!_main.Connection.Game.LaunchViaSteam(out why)) { state.CancelPreview(); _main.ShowNotice("lobby-launch", L("lobby.reason.connection")); }
                return;
            }
            state.Resolve(_host.Chat.Status, _host.Chat.Link);
        }
        private void LayoutContent()
        {
            int gap = 10, x = 14, width = Math.Max(80, Area.ContentWidth - 28), y = 14;
            foreach (var label in new[] { Heading, Help }) { int h = TextRenderer.MeasureText(label.Text ?? "", Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + 4; label.SetBounds(x, y, width, h); y += h + gap; }
            if (CodeBox.Visible) { CodeBox.SetBounds(x, y, width, Font.Height + 12); y += CodeBox.Height + gap; }
            int statusH = TextRenderer.MeasureText(Status.Text ?? "", Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + 6;
            Status.SetBounds(x, y, width, statusH); y += statusH + gap;
            foreach (var button in new[] { Primary, Secondary }) { button.SetBounds(x, y, width, Math.Max(34, Font.Height + 14)); y += button.Height + 8; }
            int actualH = TextRenderer.MeasureText(Actual.Text ?? "", Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + 6;
            Actual.SetBounds(x, y + 4, width, actualH); Area.SetContentHeight(y + actualH + 24);
        }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        { if (keyData == Keys.Escape) { Close(); return true; } return base.ProcessCmdKey(ref msg, keyData); }
    }
}
