using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using NyangTalk.Adapters.Update;
using NyangTalk.App;
using NyangTalk.Domain.Update;

namespace NyangTalk.Tests
{
    public static class UpdateDeliveryTests
    {
        private sealed class CancelHttp : ICancellableHttp
        {
            public IHttp Inner; public Action Cancel;
            public HttpResult Get(Uri url, long max, string agent) { return Inner.Get(url, max, agent); }
            public HttpResult Get(Uri url, long max, string agent, CancellationToken token, Action<long, long> progress)
            {
                if (progress != null) { progress(4096, 8192); Cancel(); token.ThrowIfCancellationRequested(); }
                return Inner.Get(url, max, agent);
            }
        }
        [Test("UX,update,cancel")]
        public static void CancellingAnAutomaticDownloadPublishesNothingAndAllowsExplicitRetry()
        {
            using (var release = new Release())
            using (var settings = SettingsWindowTests.Open(release.Rig))
            {
                Shell.Link.UpdateHttp = new CancelHttp { Inner = release.Http, Cancel = release.Rig.Form.Work.Cancel };
                settings.ShowCategory("about"); release.Button(settings, "update.checkNow").PerformClick();
                System.Windows.Forms.Application.DoEvents();
                A.Eq(release.Rig.Host.Prefs.L("work.cancelled"), Shell.Link.LastUpdateText, "cancel has its own result");
                A.Eq<string>(null, Shell.Link.ReadyVersion, "cancel does not publish a ready version");
                A.False(File.Exists(new VersionStore(release.Rig.Dir).ExeFor(Release.Version)), "no staged executable");
                Shell.Link.UpdateHttp = release.Http;
                release.Button(settings, "update.checkNow").PerformClick(); System.Windows.Forms.Application.DoEvents();
                A.Eq(Release.Version, Shell.Link.ReadyVersion, "explicit later retry uses a new cancellation token");
            }
        }
        private sealed class Release : IDisposable
        {
            public const string Version = "0.2.0";
            public readonly UiRig Rig = new UiRig("update-delivery", 0);
            public readonly FakeHttp Http = new FakeHttp();
            public readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            public byte[] Exe;
            public string AssetUrl;
            public Release()
            {
                Shell.Link.Schedule = new UpdateSchedule(DateTime.UtcNow.AddDays(1));
                Shell.Link.RunInBackground = action => action();
                Shell.Link.UpdateHttp = Http;
                Shell.Link.UpdateKeys = new List<byte[]> { Signatures.PublicOf(Key) };
                var path = UpdateTests.FakeExe(Version); Exe = File.ReadAllBytes(path);
                var request = new ReleaseRequest { Version = Version, ExePath = path, Sequence = 100, ChecksPassed = true,
                    AssetUrlBase = "https://github.com/Alexandros509/NyangTalk/releases/download", Changelog = "## [0.2.0] - test",
                    SourceDir = Path.Combine(Ctx.Root, "third_party", "sources"), Notes = { { "ko", "검사" }, { "en", "test" }, { "ja", "テスト" } } };
                request.PublishedUtc = Rig.Clock.Now;
                var result = ReleaseBuilder.Run(request, Key, Shell.Link.UpdateKeys, summary => true, (v, json, sig) =>
                {
                    Http.Put(UpdateSource.DefaultInfoUrl, Encoding.UTF8.GetBytes(json));
                    Http.Put(UpdateSource.DefaultInfoUrl + ".sig", Encoding.ASCII.GetBytes(sig));
                    AssetUrl = ReleaseInfoParser.Parse(Encoding.UTF8.GetBytes(json)).Asset.Url;
                    Http.Put(AssetUrl, Exe);
                });
                A.True(result.Uploaded, "signed release fixture is valid: " + result.StoppedAt);
            }
            public Button Button(SettingsForm settings, string key) { return settings.Area.Content.Controls.OfType<Button>().Single(b => b.Text == Rig.Host.Prefs.L(key)); }
            public void Dispose() { Rig.Dispose(); Key.Dispose(); }
        }

        [Test("20-9,update-delivery")]
        public static void ManualCheckAutomaticallyDownloadsAndStagesWhenAutoIsSelected()
        {
            using (var release = new Release())
            using (var settings = SettingsWindowTests.Open(release.Rig))
            {
                settings.ShowCategory("about");
                release.Button(settings, "update.checkNow").PerformClick(); System.Windows.Forms.Application.DoEvents();
                A.True(release.Http.Requests.Contains(release.AssetUrl), "actual check button downloads in auto mode");
                A.Eq(Release.Version, Shell.Link.ReadyVersion, "ready for restart");
                var staged = new VersionStore(release.Rig.Dir).ExeFor(Release.Version);
                A.True(File.Exists(staged), "verified executable was staged");
                A.Eq(Convert.ToBase64String(release.Exe), Convert.ToBase64String(File.ReadAllBytes(staged)), "exact signed executable");
                A.True(release.Button(settings, "update.restartNow").Enabled, "restart offered in settings");
                A.False(release.Button(settings, "update.downloadNow").Enabled, "already downloaded");
                int count = release.Http.Requests.Count;
                A.Eq(UpdateStatus.Downloaded, Shell.Link.RunUpdateCheck().Status, "rechecking keeps a ready update");
                A.Eq(count + 2, release.Http.Requests.Count, "rechecking does not download the asset twice");
                release.Rig.Form.Input.Text = "unfinished draft"; settings.RebuildNow();
                A.False(release.Button(settings, "update.restartNow").Enabled, "draft prevents restart in settings too");
            }
        }

        [Test("20-9,update-delivery")]
        public static void NotifyOnlyWaitsForDownloadButtonAndDoesNotRestartWithoutAClick()
        {
            using (var release = new Release())
            using (var settings = SettingsWindowTests.Open(release.Rig))
            {
                release.Rig.Host.Prefs.Settings.Set("update.mode", "notifyOnly");
                int restarts = 0; Shell.Link.Restart = () => restarts++;
                settings.ShowCategory("about");
                release.Button(settings, "update.checkNow").PerformClick(); System.Windows.Forms.Application.DoEvents();
                A.False(release.Http.Requests.Contains(release.AssetUrl), "notify-only never downloads automatically");
                A.Eq(Release.Version, Shell.Link.AvailableVersion, "available version remains visible");
                A.True(release.Button(settings, "update.downloadNow").Enabled, "download action exists");
                release.Button(settings, "update.downloadNow").PerformClick(); System.Windows.Forms.Application.DoEvents();
                A.Eq(Release.Version, Shell.Link.ReadyVersion, "manual download stages the verified update");
                A.Eq(0, restarts, "download never closes the messenger");
                release.Button(settings, "update.restartNow").PerformClick();
                A.Eq(1, restarts, "only the restart button applies it");
            }
        }

        [Test("20-9,update-delivery")]
        public static void FailedOrTamperedDownloadOffersRetryAndCannotStageUnverifiedBytes()
        {
            foreach (bool tamper in new[] { false, true })
            using (var release = new Release())
            using (var settings = SettingsWindowTests.Open(release.Rig))
            {
                if (tamper) { var changed = (byte[])release.Exe.Clone(); changed[changed.Length - 1] ^= 1; release.Http.Put(release.AssetUrl, changed); }
                else release.Http.Map[release.AssetUrl] = new HttpResult { Status = 503 };
                settings.ShowCategory("about");
                release.Button(settings, "update.checkNow").PerformClick(); System.Windows.Forms.Application.DoEvents();
                A.Eq<string>(null, Shell.Link.ReadyVersion, "failed download is not ready");
                A.False(File.Exists(new VersionStore(release.Rig.Dir).ExeFor(Release.Version)), "no unverified staged file");
                A.Eq(release.Rig.Host.Prefs.L("update.downloadFailed"), Shell.Link.LastUpdateText, "visible failure and retry guidance");
                A.True(release.Button(settings, "update.downloadNow").Enabled, "retry remains available");
                release.Http.Put(release.AssetUrl, release.Exe);
                release.Button(settings, "update.downloadNow").PerformClick(); System.Windows.Forms.Application.DoEvents();
                A.Eq(Release.Version, Shell.Link.ReadyVersion, "retry recovers after network or integrity failure");
            }
        }

        [Test("20-9,95-2.2,update-delivery")]
        public static void ScheduledCheckUsesTheSameAutomaticDownloadPath()
        {
            using (var release = new Release())
            {
                Shell.Link.UtcNow = () => release.Rig.Clock.Now;
                Shell.Link.Schedule = new UpdateSchedule(release.Rig.Clock.Now.AddSeconds(-31));
                Shell.Link.UpdateNotices(); System.Windows.Forms.Application.DoEvents();
                A.Eq(Release.Version, Shell.Link.ReadyVersion, "scheduled check stages automatically");
                A.Eq(1, release.Http.Requests.Count(x => x == release.AssetUrl), "one verified download per check");
            }
        }
    }
}
