using System;
using System.IO;
using System.Linq;
using NyangTalk.App;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Domain.GameLink;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class RecordingDiagnosticsTests
    {
        [Test("recording,diagnostics,privacy")]
        public static void KnownRecordingLossIsVisibleImmediatelyAndDiagnosticsAreSanitized()
        {
            using (var rig = new UiRig("recording-loss"))
            {
                rig.Step(); rig.Step();
                var file = Path.Combine(rig.Dir, "exchange", Exchange.StatusFile);
                var status = Json.Obj(Json.Parse(File.ReadAllText(file)));
                status["recording_pending"] = 2L; status["recording_written"] = 8L; status["recording_rejected"] = 3L;
                status["recording_error"] = "IOException:32";
                File.WriteAllText(file, Json.Write(status));
                rig.Form.Tick();
                A.Eq(3L, rig.Host.Chat.Status.RecordingRejected, "loss counter read from component status");
                var notice = rig.Form.Notices.Current;
                A.True(notice != null && notice.Key == "health:recording-loss", "reported loss does not wait for a new event or a twenty-second window");
                A.True(notice.Action != null && notice.ActionText == rig.Host.Prefs.L("health.recordingDetails"), "useful diagnostics action, not a promise that rereading restores missing rows");
                Shell.Link.Status = rig.Host.UserProfile + "\\private-folder 76561198000001234";
                var diagnostics = Shell.Link.Diagnostics();
                A.True(diagnostics.Contains("pending=2 written=8 rejected=3"), "copy includes bounded recorder counters");
                A.False(diagnostics.Contains("76561198000001234"), "all sections redact full IDs");
                A.False(diagnostics.Contains(rig.Host.UserProfile), "all sections redact the user folder");
                rig.Host.PrivateWords = () => new[] { "private-room" };
                rig.Host.SanitizeDiagnostic("seed the last complete snapshot");
                rig.Host.PrivateWords = () => { throw new InvalidOperationException("changing snapshot"); };
                Shell.Link.Status = "private-room";
                A.False(Shell.Link.Diagnostics().Contains("private-room"), "a failed snapshot uses the last complete privacy list");
            }
        }

        [Test("recording,diagnostics,privacy")]
        public static void ABlockedInstallLogsItsCauseWithoutTheFullUserPath()
        {
            using (var rig = new UiRig("recording-install-cause"))
            {
                Shell.Link.ReinstallText(new ReinstallReport { Outcome = ReinstallOutcome.Failed,
                    Install = new InstallResult { Outcome = InstallOutcome.Blocked, Block = PlanBlock.ForeignLoader,
                        Reasons = { Path.Combine(rig.Host.UserProfile, "private-folder", "old-plugin.dll") } } });
                var line = rig.Host.Log.Last();
                A.True(line.Contains("block=ForeignLoader") && line.Contains("reasons="), "support can distinguish why the update did not apply");
                A.False(line.Contains(rig.Host.UserProfile), "existing log redaction still applies");
            }
        }

        [Test("recording,compatibility")]
        public static void EarlierStatusFilesWithoutRecorderCountersRemainReadable()
        {
            using (var rig = new UiRig("recording-old-status"))
            {
                rig.Step(); rig.Step();
                A.Eq(0L, rig.Host.Chat.Status.RecordingRejected, "unknown older counter is not invented as loss");
                A.Eq(0L, rig.Host.Chat.Status.RecordingPending, "older status still loads");
                A.False(rig.Host.Chat.Status.RecordingReported, "missing counters are not evidence of zero lost records");
                A.True(Shell.Link.Diagnostics().Contains("recording: not-reported"), "diagnostics distinguishes unavailable telemetry");
            }
        }
    }
}
