using System;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Application;
using NyangTalk.Adapters.Update;

namespace NyangTalk.App
{
    public sealed partial class LinkServices
    {
        private void ConfigureUpdateWork(UpdateService service)
        {
            if (!_form.Work.Active) return;
            service.Cancellation = _form.Work.Token;
            service.DownloadProgress = _form.Work.Progress;
            service.PhaseChanged = phase =>
            {
                string stage = phase == UpdatePhase.Download ? "work.downloading" : phase == UpdatePhase.AssetVerification ? "work.verifying" : phase == UpdatePhase.Staging ? "work.staging" : "work.checkingUpdate";
                if (phase == UpdatePhase.Staging) _form.Work.EnterCommit(stage); else _form.Work.Report(stage);
            };
        }
        private bool StartWork(string stage, bool files, Action<string, bool> done)
        {
            if (_host.Lobby.ChangingRoom || _host.Lobby.Phase == LobbyActionPhase.StartingGame || !_form.Work.Begin(stage, files))
            { if (done != null) done(L("work.busy"), true); return false; }
            _form.RefreshWorkStatus(); return true;
        }
        private void FinishFileWork(string text, ReinstallReport report)
        {
            string details = report == null ? null : report.Why;
            if (report != null && report.Install != null && report.Install.Reasons.Count > 0) details = (details ?? "") + Environment.NewLine + string.Join(Environment.NewLine, report.Install.Reasons);
            _form.FinishWork(text, details);
        }
    }
}
