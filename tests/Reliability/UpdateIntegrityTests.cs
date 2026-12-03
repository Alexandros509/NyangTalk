using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Adapters.Storage;
using NyangTalk.Adapters.Update;
using NyangTalk.App;
using NyangTalk.Domain.Update;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class UpdateIntegrityTests
    {
        private const string Url = "https://github.com/Alexandros509/NyangTalk/releases/latest/download/update.json";
        private static Dictionary<string, object> Metadata(long sequence, DateTime published, DateTime expires, int format = 2)
        {
            return new Dictionary<string, object> {
                { "product", "nyangtalk" }, { "channel", "stable" }, { "version", "0.2.0" }, { "sequence", sequence },
                { "metadata_version", (long)format }, { "published_utc", Exchange.Iso(published) }, { "expires_utc", Exchange.Iso(expires) },
                { "asset", new Dictionary<string, object> { { "url", "https://github.com/fixture.exe" }, { "name", "fixture.exe" }, { "size", 100L }, { "sha256", new string('a', 64) } } }
            };
        }
        private static void Publish(FakeHttp http, IDictionary<string, object> metadata, ECDsa key)
        {
            var bytes = Encoding.UTF8.GetBytes(Json.Write(metadata)); http.Put(Url, bytes); http.Put(Url + ".sig", Encoding.ASCII.GetBytes(Signatures.Sign(bytes, key)));
        }
        private static UpdateService Service(FakeHttp http, string root, params ECDsa[] keys)
        {
            return new UpdateService(http, new JsonDocumentStore(Path.Combine(root, "docs")), SemVersion.Parse("0.1.12"), keys.Select(Signatures.PublicOf), root)
            { InfoUrl = new Uri(Url), UtcNow = () => Fake.T0 };
        }
        [Test("R10,integrity")]
        public static void SignedExpiryFutureClockAndFormatRollbackAreDifferentFailures()
        {
            using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var http = new FakeHttp(); var svc = Service(http, Ctx.NewDir("freshness"), key);
                Publish(http, Metadata(1, Fake.T0, Fake.T0.AddDays(1), 1), key); A.Eq(UpdateStatus.UpdateAvailable, svc.Check(Fake.T0).Status, "first-hop legacy metadata remains readable");
                Publish(http, Metadata(2, Fake.T0, Fake.T0.AddDays(1)), key); A.Eq(UpdateStatus.UpdateAvailable, svc.Check(Fake.T0).Status, "v2 accepted");
                Publish(http, Metadata(3, Fake.T0, Fake.T0.AddDays(1), 1), key); A.Eq(UpdateStatus.Refused, svc.Check(Fake.T0).Status, "v1 cannot weaken freshness after v2");
                Publish(http, Metadata(3, Fake.T0.AddDays(-2), Fake.T0.AddDays(-1)), key); A.Eq(UpdateStatus.MetadataExpired, svc.Check(Fake.T0).Status, "freeze detected");
                Publish(http, Metadata(3, Fake.T0.AddDays(2), Fake.T0.AddDays(3)), key); A.Eq(UpdateStatus.ClockInvalid, svc.Check(Fake.T0).Status, "clock problem distinguished");
                A.Eq(2L, svc.HighestSequence, "unacceptable metadata does not advance trust");
            }
        }
        [Test("R10,integrity")]
        public static void ASequenceCannotBeReusedForDifferentSignedMetadata()
        {
            using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var http = new FakeHttp(); var svc = Service(http, Ctx.NewDir("sequence-content"), key); var meta = Metadata(7, Fake.T0, Fake.T0.AddDays(1));
                Publish(http, meta, key); A.Eq(UpdateStatus.UpdateAvailable, svc.Check(Fake.T0).Status, "first");
                A.Eq(UpdateStatus.UpdateAvailable, svc.Check(Fake.T0).Status, "identical recheck allowed");
                meta["notes"] = new Dictionary<string, object> { { "ko", "different signed content" } }; Publish(http, meta, key);
                var result = svc.Check(Fake.T0); A.Eq(UpdateStatus.Refused, result.Status, "content must use a new sequence");
                A.True(result.Detail.Contains("same sequence"), "diagnostic identifies integrity failure");
            }
        }
        [Test("R10,integrity")]
        public static void EmbeddedNextKeyWorksButAnAnnouncedUnknownKeyIsNotTrusted()
        {
            using (var current = ECDsa.Create(ECCurve.NamedCurves.nistP256)) using (var next = ECDsa.Create(ECCurve.NamedCurves.nistP256)) using (var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var http = new FakeHttp(); var svc = Service(http, Ctx.NewDir("key-rollover"), current, next); var meta = Metadata(1, Fake.T0, Fake.T0.AddDays(1));
                meta["next_keys"] = new List<object> { Signatures.Fingerprint(Signatures.PublicOf(stranger)) };
                Publish(http, meta, current); A.Eq(UpdateStatus.UpdateAvailable, svc.Check(Fake.T0).Status, "current embedded key");
                meta["sequence"] = 2L; Publish(http, meta, next); A.Eq(UpdateStatus.UpdateAvailable, svc.Check(Fake.T0).Status, "overlap release accepts embedded successor");
                meta["sequence"] = 3L; Publish(http, meta, stranger); A.Eq(UpdateStatus.BadSignature, svc.Check(Fake.T0).Status, "announcement alone cannot add trust");
            }
        }
        [Test("R10,integrity")]
        public static void StageFailureKeepsThePreviouslyReadyAssetAndReportsItsPhase()
        {
            using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var root = Ctx.NewDir("stage-failure"); var http = new FakeHttp(); var svc = Service(http, root, key); var store = new VersionStore(root);
                store.Stage("0.1.13", UpdateTests.FakeExe("0.1.13"), false); var previous = ModParking.Sha256(store.ExeFor("0.1.13"));
                var binary = File.ReadAllBytes(UpdateTests.FakeExe("0.2.0")); var meta = Metadata(10, Fake.T0, Fake.T0.AddDays(1));
                var asset = (Dictionary<string, object>)meta["asset"]; asset["size"] = (long)binary.Length; asset["sha256"] = Payload.Hash(binary); http.Put("https://github.com/fixture.exe", binary);
                Publish(http, meta, key); var check = svc.Check(Fake.T0); var trace = new List<string>(); svc.Report = trace.Add;
                try
                {
                    AtomicFile.FailureInjector = file => file.StartsWith(Path.Combine(root, "versions"), StringComparison.OrdinalIgnoreCase) ? new IOException("locked fixture") : null;
                    var result = svc.Download(check); A.Eq(UpdateStatus.StageFailed, result.Status, "failure isolated to stage"); A.Eq(UpdatePhase.Staging, result.Phase, "phase recorded");
                }
                finally { AtomicFile.FailureInjector = null; }
                A.Eq("0.1.13", Json.Str(store.Load(), "staged"), "old ready pointer preserved"); A.Eq(previous, ModParking.Sha256(store.ExeFor("0.1.13")), "old verified bytes intact");
                A.True(trace.Any(s => s.Contains("Staging")), "support log has failure phase");
            }
        }
        [Test("R10,integrity")]
        public static void DamagedTrustStateAndAnOldCheckCannotWeakenAcceptedSequence()
        {
            using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var root = Ctx.NewDir("trust-state"); var http = new FakeHttp(); var svc = Service(http, root, key);
                Publish(http, Metadata(8, Fake.T0, Fake.T0.AddDays(1)), key); var old = svc.Check(Fake.T0);
                Publish(http, Metadata(9, Fake.T0, Fake.T0.AddDays(1)), key); A.Eq(UpdateStatus.UpdateAvailable, svc.Check(Fake.T0).Status, "higher sequence accepted");
                A.Eq(UpdateStatus.Refused, svc.Download(old).Status, "old check cannot download after trust advanced");
                File.WriteAllText(Path.Combine(root, "docs", UpdateService.StateDoc + ".json"), "{corrupt");
                svc = Service(http, root, key);
                A.Eq(UpdateStatus.StateNotSaved, svc.Check(Fake.T0).Status, "damaged state fails closed instead of accepting rollback");
                A.False(svc.Block(SemVersion.Parse("0.2.0")), "rollback bookkeeping cannot overwrite damaged sequence trust");
                A.Eq(UpdateStatus.StateNotSaved, svc.Check(Fake.T0).Status, "quarantined state does not look like first install");
            }
        }

        [Test("R10,integrity")]
        public static void AFailedLaterCheckKeepsTheReadyBanner()
        {
            using (var rig = new UiRig("ready-recheck", 1))
            {
                Shell.Link.ReadyVersion = "0.2.0"; Shell.Link.UpdateHttp = new FakeHttp();
                var result = Shell.Link.RunUpdateCheck(); A.Eq(UpdateStatus.CheckFailed, result.Status, "offline check failed");
                A.True(Shell.Link.LastUpdateBand != null && Shell.Link.LastUpdateBand.Contains("0.2.0"), "previously ready action stays visible");
            }
        }
    }
}
