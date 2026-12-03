using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Adapters.Storage;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class FileBoundaryAndRecoveryTests
    {
        private static void Junction(string link, string target)
        {
            var script = "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path '" + link.Replace("'", "''") + "' -Value '" + target.Replace("'", "''") + "' | Out-Null";
            var start = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardError = true, RedirectStandardOutput = true };
            using (var p = Process.Start(start)) { A.True(p.WaitForExit(10000), "junction fixture creation finishes"); A.Eq(0, p.ExitCode, p.StandardError.ReadToEnd()); }
        }
        private static void RemoveJunction(string link)
        {
            if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) Directory.Delete(link);
        }
        [Test("R05,R09,integrity")]
        public static void AFileCreatedDuringRestoreIsNeverDeletedAndTheArchiveStaysRecoverable()
        {
            var root = Ctx.NewDir("restore-publication"); var game = Path.Combine(root, "game"); Directory.CreateDirectory(game);
            var original = Path.Combine(game, "winhttp.dll"); File.WriteAllText(original, "earlier bytes");
            var archive = Path.Combine(root, "archive");
            var parking = new ModParking(new JsonDocumentStore(Path.Combine(root, "docs")), archive);
            A.Eq(ParkOutcome.Done, parking.ParkAll(game).Outcome, "fixture parked");
            parking.RestoreBeforePublish = file => File.WriteAllText(file, "new user file");
            A.Eq(ParkOutcome.Failed, parking.RestoreAll(game).Outcome, "publication conflict reported");
            A.Eq("new user file", File.ReadAllText(original), "concurrent user file is preserved");
            A.True(Directory.GetFiles(archive, "winhttp.dll", SearchOption.AllDirectories).Any(p => File.ReadAllText(p) == "earlier bytes"), "original archive is kept for later recovery");
            A.Eq(0, Directory.GetFiles(game, "*.nyangtalk-restore-*").Length, "only owned temporary copy cleaned up");
            File.Delete(original); parking.RestoreBeforePublish = null;
            A.Eq(ParkOutcome.Done, parking.RestoreAll(game).Outcome, "restore can be retried after conflict resolved");
            A.Eq("earlier bytes", File.ReadAllText(original), "original bytes restored exactly");
        }

        [Test("R05,integrity")]
        public static void RootAndNestedJunctionsNeverMoveTheOutsideSentinel()
        {
            foreach (var kind in new[] { "game", "BepInEx", "plugins", "archive" })
            {
                var root = Ctx.NewDir("boundary-" + kind); var game = Path.Combine(root, "game"); var outside = Path.Combine(root, "outside"); var archive = Path.Combine(root, "archive");
                Directory.CreateDirectory(outside); var sentinel = Path.Combine(outside, "sentinel.dll"); File.WriteAllText(sentinel, "outside-original");
                string link;
                if (kind == "game") { link = game; Junction(link, outside); }
                else
                {
                    Directory.CreateDirectory(game);
                    link = kind == "archive" ? archive : Path.Combine(game, "BepInEx", kind == "plugins" ? "plugins" : "");
                    Directory.CreateDirectory(Path.GetDirectoryName(link.TrimEnd('\\'))); Junction(link, outside);
                }
                try
                {
                    var park = new ModParking(new JsonDocumentStore(Path.Combine(root, "docs")), archive) { GameRunning = () => false };
                    var result = park.ParkAll(game);
                    A.Eq(0, result.Moved.Count, kind + ": no outside item moved"); A.Eq("outside-original", File.ReadAllText(sentinel), "outside bytes unchanged");
                    if (kind == "game" || kind == "BepInEx" || kind == "archive") A.Eq(ParkOutcome.Failed, result.Outcome, "unsafe root refused explicitly");
                }
                finally { RemoveJunction(link); }
            }
        }
        [Test("R05,integrity")]
        public static void DirectoryLeasePreventsAPathSwapUntilTheMutationEnds()
        {
            var game = Ctx.NewDir("directory-lease"); var bep = Path.Combine(game, "BepInEx"); Directory.CreateDirectory(bep);
            using (var lease = new PathBoundary.Lease())
            {
                lease.Protect(game, bep);
                A.Throws<IOException>(() => Directory.Move(bep, bep + "-aside"), "ancestor cannot be replaced by a junction during operation");
            }
            Directory.Move(bep, bep + "-aside"); A.True(Directory.Exists(bep + "-aside"), "lease is released");
            A.Throws<InvalidDataException>(() => PathBoundary.Check(game, Path.Combine(game, "..", "outside")), "lexical escape refused too");
        }

        private static Installer NewInstaller(string game, string data)
        { return new Installer(new JsonDocumentStore(Path.Combine(data, "docs")), data) { IsGameRunning = () => false }; }
        private static Payload PayloadFor(string version)
        {
            var p = new Payload { Version = version };
            foreach (var file in new[] { @"BepInEx\core\BepInEx.dll", "winhttp.dll", Installer.PluginDll, Installer.PluginDir + @"\contract.json" })
                p.Add(file, Encoding.UTF8.GetBytes(version + ":" + file), false);
            return p;
        }
        [Test("R09,integrity")]
        public static void InterruptedInstallRecoversFilesAndOwnershipBeforeAnotherInstall()
        {
            foreach (var stage in new[] { "prepared", "action-1", "record" })
            {
                var game = Ctx.NewDir("interrupted-game"); var data = Ctx.NewDir("interrupted-data"); File.WriteAllText(Path.Combine(game, "BongoCat.exe"), "fixture");
                var installer = NewInstaller(game, data); var payload = PayloadFor("0.1.7");
                try { InstallJournal.Checkpoint = s => { if (s == stage) throw new InstallInterruption(); }; A.Throws<InstallInterruption>(() => installer.Install(game, payload), stage + ": simulated terminated process"); }
                finally { InstallJournal.Checkpoint = null; }
                installer = NewInstaller(game, data);
                var recovery = installer.RecoverPending(game);
                A.Eq(InstallOutcome.NothingToDo, recovery.Outcome, "recovery finished: " + recovery);
                A.True(recovery.Reasons.Any(s => s.Contains("recovered")), "recovery reported");
                A.True(installer.LoadRecord() == null, "uncommitted new ownership removed");
                A.True(payload.Files.All(f => !File.Exists(Path.Combine(game, f.RelativePath))), "new game files rolled back");
                A.Eq(InstallOutcome.Done, installer.Install(game, payload).Outcome, "clean installation succeeds afterwards");
            }
        }
        [Test("R09,integrity")]
        public static void RecoveryPreservesAnUnexpectedUserChange()
        {
            var game = Ctx.NewDir("recovery-user-change"); var data = Ctx.NewDir("recovery-user-data"); var payload = PayloadFor("0.1.7");
            try { InstallJournal.Checkpoint = s => { if (s == "action-1") throw new InstallInterruption(); }; A.Throws<InstallInterruption>(() => NewInstaller(game, data).Install(game, payload), "interrupt"); }
            finally { InstallJournal.Checkpoint = null; }
            var changed = payload.Files.Select(f => Path.Combine(game, f.RelativePath)).First(File.Exists); File.WriteAllText(changed, "user modified this");
            var result = NewInstaller(game, data).RecoverPending(game);
            A.Eq(InstallOutcome.Failed, result.Outcome, "unknown change blocks automated overwrite");
            A.Eq("user modified this", File.ReadAllText(changed), "user bytes preserved");
            A.True(Directory.GetFiles(data, "install-recovery-*.json").Length == 1, "recovery evidence retained");
        }
        [Test("R09,integrity")]
        public static void ConcurrentInstallerIsBlockedByTheGameScopedMutex()
        {
            var game = Ctx.NewDir("concurrent-install"); var data = Ctx.NewDir("concurrent-data");
            using (var prepared = new ManualResetEvent(false)) using (var finish = new ManualResetEvent(false))
            {
                Exception failed = null; InstallResult first = null;
                InstallJournal.Checkpoint = stage => { if (stage == "prepared") { prepared.Set(); if (!finish.WaitOne(10000)) throw new Exception("fixture timeout"); } };
                var worker = new Thread(() => { try { first = NewInstaller(game, data).Install(game, PayloadFor("0.1.7")); } catch (Exception ex) { failed = ex; } });
                try
                {
                    worker.Start(); A.True(prepared.WaitOne(10000), "first transaction owns the lock");
                    A.Eq(InstallOutcome.Blocked, NewInstaller(game, data).Install(game, PayloadFor("0.1.7")).Outcome, "second process-like instance cannot interleave");
                }
                finally { finish.Set(); worker.Join(10000); InstallJournal.Checkpoint = null; }
                if (failed != null) throw failed; A.True(first != null && first.Outcome == InstallOutcome.Done, "first transaction finishes");
            }
        }
        [Test("R08,integrity")]
        public static void AutomationRequiresApprovedBytesAndKeepsThemStableWhileEnabled()
        {
            var root = Ctx.NewDir("automation-profile"); var a = Path.Combine(root, "a.dll"); var b = Path.Combine(root, "b.dll");
            File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
            var profile = new AutomationProfile { Id = "fixture" }; profile.Files.Add("a.dll", ModParking.Sha256(a)); profile.Files.Add("b.dll", ModParking.Sha256(b));
            using (var checkedFiles = AutomationValidation.Check(root, new[] { profile }))
            {
                A.True(checkedFiles.Supported, "exact files approved");
                A.Throws<IOException>(() => File.WriteAllText(a, "changed"), "validated file cannot change between validation and invocation");
            }
            File.WriteAllText(a, "changed");
            using (var checkedFiles = AutomationValidation.Check(root, new[] { profile })) A.False(checkedFiles.Supported, "same member names do not approve changed bytes");
            using (var checkedFiles = AutomationValidation.Check(root, new AutomationProfile[0])) A.False(checkedFiles.Supported, "unknown build fails closed");
        }
    }
}
