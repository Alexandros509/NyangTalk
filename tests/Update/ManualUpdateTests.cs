using System;
using System.IO;
using NyangTalk.Adapters.Update;

namespace NyangTalk.Tests
{
    public static class ManualUpdateTests
    {
        private static VersionStore Installed(string root)
        {
            var file = Path.Combine(root, "old.exe"); File.WriteAllText(file, "old");
            var store = new VersionStore(root); store.Stage("0.1.9", file, false);
            store.ActivateStaged("0.1.8"); store.ConfirmStarted("0.1.9");
            return store;
        }

        [Test("20-9,update-delivery")]
        public static void NewerDownloadedExecutableNeverHandsBackToAnOlderCachedVersion()
        {
            var store = Installed(Ctx.NewDir("manual-newer"));
            int starts = 0;
            var launcher = new Launcher(store) { Start = (exe, args) => { starts++; return null; } };
            string rolledBack;
            A.Eq(Launcher.Outcome.RunSelf, launcher.OnStart("0.1.11", false, out rolledBack), "run the newly downloaded version");
            A.Eq(0, starts, "never launch the older cached executable");
            A.Eq<string>(null, rolledBack, "not an update failure or rollback");
        }

        [Test("20-9,update-delivery")]
        public static void ConfirmedManualStartCachesTheNewVersionAndPreservesRollbackAndFutureStage()
        {
            var root = Ctx.NewDir("manual-confirm"); var store = Installed(root);
            var future = Path.Combine(root, "future.exe"); File.WriteAllText(future, "future"); store.Stage("0.2.0", future, false);
            var download = Path.Combine(root, "download.exe"); File.WriteAllText(download, "new verified running executable");
            A.True(store.ConfirmManualStart("0.1.11", download, true), "adopt a successfully shown manual update");
            A.Eq("0.1.11", store.Current, "new current"); A.Eq("0.1.9", store.Previous, "rollback copy retained");
            A.Eq("new verified running executable", File.ReadAllText(store.ExeFor("0.1.11")), "fixed launcher has its own copy");
            A.Eq<string>(null, store.PendingConfirm, "already running successfully");
            A.True(store.TakeGamePayloadNotice("0.1.11"), "connector update notice retained");
            A.Eq("0.2.0", store.ActivateStaged("0.1.11"), "future update remains staged");
        }

        [Test("20-9,update-delivery")]
        public static void ManualFirstStartCachesTheVersionWhenNoVersionStateExists()
        {
            var root = Ctx.NewDir("manual-first"); var store = new VersionStore(root);
            var file = Path.Combine(root, "download.exe"); File.WriteAllText(file, "first running version");
            A.True(store.ConfirmManualStart("0.1.11", file, false), "first manual version is registered");
            A.Eq("0.1.11", store.Current, "fixed launcher can find the first version");
            A.Eq<string>(null, store.Previous, "no invented previous version");
            A.Eq("first running version", File.ReadAllText(store.ExeFor("0.1.11")), "download can later be deleted");
        }

        [Test("20-9,update-delivery")]
        public static void SameOrOlderManualExecutableCannotReplaceCurrentVersion()
        {
            var store = Installed(Ctx.NewDir("manual-older"));
            A.False(store.ConfirmManualStart("0.1.8", "does-not-exist.exe", true), "older versions are ignored before copying");
            A.False(store.ConfirmManualStart("0.1.9", store.ExeFor("0.1.9"), false), "same version is left in place");
            A.Eq("0.1.9", store.Current, "current preserved");
        }
    }
}
