using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Domain.GameLink;
using NyangTalk.Shared;

namespace NyangTalk.App
{
    public sealed partial class LinkServices
    {
        private bool _setupRequested;
        public void OpenConnectionSetup() { _setupRequested = true; _form.OpenSettings("link"); }
        public sealed class ConnectionPlan
        { public string Folder, Block, Details, Items, InstalledVersion, IncludedVersion; public bool MoveEarlier, RestartGame, Installed, FilesCurrent, RestartOnly; }
        public ConnectionPlan InspectConnectionPlan(Payload included = null)
        {
            var plan = new ConnectionPlan { Folder = Location.ForFileOperation(), RestartGame = Game.IsRunning };
            if (plan.Folder == null) { plan.Block = "folder"; return plan; }
            try
            {
                PathBoundary.Check(plan.Folder, plan.Folder);
                List<string> notMovable; var names = ModParking.Candidates(plan.Folder, out notMovable);
                var files = Parking.Foreign(plan.Folder);
                var record = Installer.LoadRecord(); string broken;
                var saved = _host.Docs.Load(Installer.RecordDoc, out broken); object savedFolder;
                bool sameFolder = saved != null && saved.TryGetValue("game_dir", out savedFolder) && savedFolder is string
                    && string.Equals(Path.GetFullPath((string)savedFolder).TrimEnd('\\'), Path.GetFullPath(plan.Folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                bool ownsLoader = sameFolder && record != null && record.Find(@"BepInEx\core\BepInEx.dll") != null;
                plan.Installed = sameFolder && record != null && Installer.PluginPresent(plan.Folder);
                plan.InstalledVersion = plan.Installed ? record.ComponentVersion : null;
                // These are generated after our installation. They remain in place during an ordinary update.
                // Foreign() itself is unchanged: a real earlier setup is still archived with all of its data.
                if (ownsLoader && plan.Installed) files = files.Where(f => !IsOwnLoaderRuntimeFile(f)).ToList();
                plan.Items = string.Join("\n", names.Concat(files).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                plan.MoveEarlier = names.Count > 0 || files.Count > 0 || (Installer.LoaderPresent(plan.Folder) && !ownsLoader);
                var payload = included ?? LoadPayload(); plan.IncludedVersion = payload.Version;
                if (plan.Installed && ownsLoader && !plan.MoveEarlier && payload.HasLoader && payload.Files.Count > 0)
                {
                    var state = Installer.ReadState(plan.Folder, payload.Files.Select(f => f.RelativePath), record);
                    plan.FilesCurrent = record.ComponentVersion == payload.Version && payload.Files.All(f => state.Hash(f.RelativePath) == f.Sha256);
                }
                var status = _host.Chat.Status;
                plan.RestartOnly = plan.FilesCurrent && plan.RestartGame && (LoaderNotLoaded || (status != null && status.ProducerVersion != plan.IncludedVersion));
                if (plan.FilesCurrent && !plan.RestartOnly) plan.RestartGame = false;
                plan.Details = plan.Folder + (plan.MoveEarlier ? Environment.NewLine + Path.Combine(_host.DataRoot, "parked-mods") : "")
                    + (files.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, files.Take(80)) : "");
                if (notMovable.Count > 0) { plan.Block = "remaining"; plan.Details += Environment.NewLine + string.Join(Environment.NewLine, notMovable); }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)) throw;
                plan.Block = ex is InvalidDataException ? "boundary" : "access"; plan.Details = ex.Message;
            }
            return plan;
        }
        private static bool IsOwnLoaderRuntimeFile(string relative)
        {
            var path = relative.Replace('/', '\\');
            return path.Equals(@"BepInEx\LogOutput.log", StringComparison.OrdinalIgnoreCase)
                || path.Equals(@"BepInEx\config\BepInEx.cfg", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(@"BepInEx\cache\", StringComparison.OrdinalIgnoreCase);
        }
        private string PlanText(ConnectionPlan plan)
        {
            if (plan.Block != null) return L("flow.block." + plan.Block);
            if (plan.FilesCurrent && !plan.RestartOnly) return string.Format(L("flow.currentConnection"), plan.IncludedVersion);
            string impact = plan.RestartOnly ? L("flow.restartOnly") : L(plan.Installed ? "flow.updateOwned" : "flow.freshConnection");
            if (plan.Installed) impact += "\n" + string.Format(L("flow.connectionVersions"), plan.InstalledVersion, plan.IncludedVersion);
            return impact + (plan.MoveEarlier ? "\n" + L("flow.parkImpact") : "")
                + (plan.RestartGame ? "\n" + L("flow.restartImpact") : "\n" + L("flow.gameStaysClosed"))
                + "\n" + string.Format(L("flow.confirmAction"), L(plan.RestartOnly ? "flow.restartApply" : plan.MoveEarlier ? "flow.parkApply" : "flow.apply"));
        }
        private void ConnectionSetupPage(SettingsPage page)
        {
            var note = page.Note(L("flow.setupHelp"), false); note.Name = "connection-plan";
            ConnectionPlan plan = null;
            var begin = page.Button(L("flow.setup"), null, null); begin.Name = "connection-setup";
            var apply = page.Button(L("flow.apply"), null, null); apply.Name = "connection-apply"; apply.Visible = false;
            var cancel = page.Button(L("work.cancel"), null, null); cancel.Visible = false;
            var details = page.Button(L("flow.details"), null, null); details.Visible = false;
            Action inspect = () =>
            {
                if (!_form.Work.Begin("work.checking", false, true)) { note.Text = L("work.busy"); page.Reveal(note); return; }
                begin.Enabled = false; apply.Visible = cancel.Visible = details.Visible = false;
                note.Text = L("work.checking"); page.Reveal(note); _form.RefreshWorkStatus();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    ConnectionPlan found = null; string error = null;
                    try { _form.Work.Token.ThrowIfCancellationRequested(); found = InspectConnectionPlan(); _form.Work.Token.ThrowIfCancellationRequested(); }
                    catch (OperationCanceledException) { error = "work.cancelled"; }
                    catch (Exception ex) { error = "flow.block.access"; _host.AddLog("connection preview: " + ex.GetType().Name + ": " + ex.Message); }
                    if (_form.IsDisposed || !_form.IsHandleCreated) return;
                    _form.BeginInvoke((Action)(() =>
                    {
                        _form.Work.End();
                        if (begin.IsDisposed) { _form.FinishWork(L(error ?? "flow.previewReady")); return; }
                        begin.Enabled = true; plan = found;
                        begin.Text = L(found != null && found.Block == "folder" ? "link.chooseFolder" : "flow.setup");
                        note.Text = error == null ? PlanText(found) : L(error); page.SetNoteWarn(note, error != null || found.Block != null);
                        apply.Visible = found != null && found.Block == null && error == null && (!found.FilesCurrent || found.RestartOnly);
                        cancel.Visible = apply.Visible; details.Visible = found != null && !string.IsNullOrEmpty(found.Details);
                        apply.Text = L(found != null && found.RestartOnly ? "flow.restartApply" : found != null && found.MoveEarlier ? "flow.parkApply" : "flow.apply"); page.Reveal(apply.Visible ? (Control)apply : note);
                    }));
                });
            };
            begin.Click += (s, e) => { if (plan != null && plan.Block == "folder") PickFolder(Form.ActiveForm ?? _form); inspect(); };
            details.Click += (s, e) => { var entry = _form.Notices.Get(NoticeKind.Operation); _form.ShowDetails(plan != null ? plan.Details : entry == null ? null : entry.Details); };
            cancel.Click += (s, e) => { plan = null; apply.Visible = cancel.Visible = details.Visible = false; note.Text = L("flow.setupHelp"); page.Relayout(); };
            apply.Click += (s, e) =>
            {
                if (plan == null || plan.Block != null || Busy) return;
                var accepted = plan; plan = null; apply.Visible = cancel.Visible = false;
                ExecuteConnectionPlan(accepted, (text, failed) => { if (note.IsDisposed) return; note.Text = text; page.SetNoteWarn(note, failed); details.Visible = LastReinstall != null && IsFailure(LastReinstall); page.Reveal(note); });
            };
            page.Buttons(begin, apply, cancel, details);
            page.Watch(begin, () => { begin.Enabled = !Busy; apply.Enabled = !Busy; if (_form.Work.Active) { note.Text = _form.WorkText; page.Relayout(); } });
            if (_setupRequested) { _setupRequested = false; _form.BeginInvoke((Action)(() => { if (!begin.IsDisposed) inspect(); })); }
        }
        public void ExecuteConnectionPlan(ConnectionPlan accepted, Action<string, bool> done)
        {
            if (accepted == null || accepted.Block != null || accepted.Folder == null) { done(L("flow.planChanged"), true); return; }
            if (accepted.FilesCurrent && !accepted.RestartOnly) { done(string.Format(L("flow.currentConnection"), accepted.IncludedVersion), false); return; }
            ParkResult parked = null;
            RunFlow(accepted.Folder, dir =>
            {
                // If the game was opened after the preview, the user's earlier consent did not include closing it.
                var fresh = InspectConnectionPlan();
                if (fresh.Folder != accepted.Folder || fresh.Block != null || fresh.Items != accepted.Items || (!accepted.MoveEarlier && fresh.MoveEarlier) || (accepted.RestartOnly && !fresh.FilesCurrent))
                    return new InstallResult { Outcome = InstallOutcome.Failed, Reasons = { "preview-changed" } };
                if (accepted.MoveEarlier)
                {
                    _form.Work.Report("work.parking"); parked = Parking.ParkAll(dir);
                    if (parked.Outcome != ParkOutcome.Done && parked.Outcome != ParkOutcome.NothingToPark)
                        return new InstallResult { Outcome = InstallOutcome.Failed, Reasons = { parked.Why ?? string.Join(", ", parked.Skipped) } };
                }
                if (accepted.RestartOnly) return new InstallResult { Outcome = InstallOutcome.NothingToDo };
                _form.Work.Report("work.installing"); return Installer.Install(dir, LoadPayload());
            }, r =>
            {
                if (r.Install != null && r.Install.Reasons.Contains("preview-changed")) return L("flow.planChanged");
                if (IsFailure(r)) return FriendlyFileResult(r, ReinstallText(r));
                if (parked != null && parked.Moved.Count > 0) return L("flow.parkComplete") + (r.Outcome == ReinstallOutcome.Relaunched ? " " + L("install.askedSteam") : "");
                return ReinstallText(r);
            }, done, () => accepted.RestartGame);
        }
        private string FriendlyFileResult(ReinstallReport report, string fallback)
        {
            if (!IsFailure(report)) return fallback;
            if (report.Outcome == ReinstallOutcome.GameDidNotClose) return L("flow.closeGameFailed");
            if (report.Outcome == ReinstallOutcome.RelaunchFailed) return L("flow.openGameFailed");
            if (report.Install != null && report.Install.Block == PlanBlock.ForeignLoader) return L("flow.block.remaining");
            return L("flow.installFailed");
        }
    }
}
