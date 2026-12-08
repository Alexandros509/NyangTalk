using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.CSharp;
using NyangTalk.App.Platform;
using NyangTalk.App;
using NyangTalk.Adapters.Storage;
using NyangTalk.Domain.Update;
using NyangTalk.Application;
using NyangTalk.Domain.Sending;
using NyangTalk.Domain.Conversation;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class ConnectionLifecycleTests
    {
        [Test("R06,integrity")]
        public static void ReplacedClearedAndDisabledBusesHaveExactlyOneActiveHandler()
        {
            var first = new ArrayList(); var second = new ArrayList(); var emotes = new ArrayList(); var owner = new object();
            Action<string> chat = _ => { }; Action<int> emote = _ => { };
            using (var subscription = new BusSubscription())
            {
                for (int i = 0; i < 50; i++) A.True(subscription.Rebind(owner, first, emotes, chat, emote), "ready");
                A.Eq(1, first.Count, "no duplicate callbacks"); A.Eq(1, emotes.Count, "emote callback once");
                first.Clear(); subscription.Rebind(owner, first, emotes, chat, emote); A.Eq(1, first.Count, "cleared bus repaired");
                subscription.Rebind(new object(), second, emotes, chat, emote);
                A.Eq(0, first.Count, "old bus detached"); A.Eq(1, second.Count, "new bus attached");
                subscription.Dispose(); A.Eq(0, second.Count, "disabled callback removed"); A.Eq(0, emotes.Count, "emote detached too");
                subscription.Rebind(owner, second, emotes, chat, emote); A.Eq(1, second.Count, "re-enable rebinds");
            }
            A.Eq(0, second.Count, "destroy detaches");
        }

        [Test("R06,integrity,callback-flood")]
        public static void ARepeatedEmoteBindingFailureNeverAccumulatesChatCallbacks()
        {
            var owner = new object(); var chat = new System.Collections.Generic.List<Action<string>>();
            var emotes = new System.Collections.Generic.List<Action<string>>();
            int received = 0; Action<string> handler = _ => received++; Action<int> wrongPayload = _ => { };
            using (var subscriptions = new BusSubscription())
            {
                for (int i = 0; i < 14560; i++)
                    A.Throws<ArgumentException>(() => subscriptions.Rebind(owner, (IList)chat, (IList)emotes, handler, wrongPayload), "emote binding failed after chat binding");
                A.Eq(1, chat.Count, "four hours of retries still own one chat callback");
                chat[0]("one actual event"); A.Eq(1, received, "one game event reaches the recorder once");
            }
            A.Eq(0, chat.Count, "disable releases the callback");
        }

        private sealed class ChangedEmoteMessage { }
        [Test("R06,integrity,callback-flood")]
        public static void HistoricalPartialHookFailureExplainsTheIdenticalDuplicationMultiplier()
        {
            // The 0.1.5 order: append chat; append the old int callback to the changed emote bus; mark hooked.
            System.Collections.IList chat = new List<Action<ulong, string>>();
            System.Collections.IList emotes = new List<Action<ulong, ChangedEmoteMessage>>();
            int received = 0, failures = 0; bool hooked = false;
            for (int i = 0; i < 14560; i++)
            {
                if (hooked) break;
                try
                {
                    chat.Add(new Action<ulong, string>((sender, body) => received++));
                    emotes.Add(new Action<ulong, int>((sender, emote) => { }));
                    hooked = true;
                }
                catch (ArgumentException) { failures++; }
            }
            A.Eq(14560, failures, "the typed emote bus rejects the old callback before hooked becomes true");
            foreach (Action<ulong, string> callback in chat) callback(1, "one native message");
            A.Eq(14560, received, "one event repeats once for every failed setup pass without another program");
        }

        [Test("R02,integrity")]
        public static void NativeBubbleAndObservedNetworkEntryAreDifferentEvidence()
        {
            var core = Path.Combine(Ctx.Root, "third_party", "BepInEx", "payload", "BepInEx", "core");
            var dir = Ctx.NewDir("native-observer"); var output = Path.Combine(dir, "ObserverFixture" + Guid.NewGuid().ToString("N") + ".dll");
            const string fixture = @"using System.Runtime.CompilerServices;
public static class FixtureNetwork { public static int Sent; [MethodImpl(MethodImplOptions.NoInlining)] public static void Send(string s) { Sent++; } }
public sealed class FixtureSpeech { public bool Blocked; public string Bubble; [MethodImpl(MethodImplOptions.NoInlining)] public void Send(string s) { if(!Blocked) FixtureNetwork.Send(s); Bubble=s; } }";
            using (var compiler = new CSharpCodeProvider())
            {
                var options = new CompilerParameters { GenerateExecutable = false, OutputAssembly = output };
                options.ReferencedAssemblies.Add(Path.Combine(core, "0Harmony.dll"));
                var result = compiler.CompileAssemblyFromSource(options, File.ReadAllText(Path.Combine(Ctx.Root, "src", "Plugin", "NetworkObserver.cs")), fixture);
                A.False(result.Errors.HasErrors, string.Join("; ", result.Errors.Cast<CompilerError>().Select(e => e.ErrorText)));
            }
            ResolveEventHandler resolve = (s, e) => { var file = Path.Combine(core, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(file) ? Assembly.LoadFrom(file) : null; };
            AppDomain.CurrentDomain.AssemblyResolve += resolve;
            try
            {
                var assembly = Assembly.LoadFrom(output); var type = assembly.GetType("NyangTalk.GameLink.NetworkObserver");
                var network = assembly.GetType("FixtureNetwork"); var speech = assembly.GetType("FixtureSpeech"); var cat = Activator.CreateInstance(speech);
                var observer = Activator.CreateInstance(type);
                using ((IDisposable)observer)
                {
                    type.GetMethod("Install").Invoke(observer, new object[] { network.GetMethod("Send") });
                    var text = "START,\"휴식\""; Action send = () => speech.GetMethod("Send").Invoke(cat, new object[] { text });
                    var invoke = type.GetMethod("Invoke");
                    speech.GetField("Blocked").SetValue(cat, true);
                    A.Eq(false, (bool)invoke.Invoke(observer, new object[] { text, send }), "local bubble is not a network receipt");
                    A.Eq(text, (string)speech.GetField("Bubble").GetValue(cat), "game's local behavior unchanged");
                    speech.GetField("Blocked").SetValue(cat, false);
                    A.Eq(true, (bool)invoke.Invoke(observer, new object[] { text, send }), "actual native send observed for quoted Korean text");
                    A.Eq(1, (int)network.GetField("Sent").GetValue(null), "original method ran exactly once");
                }
                speech.GetMethod("Send").Invoke(cat, new object[] { "after dispose" });
                A.Eq(2, (int)network.GetField("Sent").GetValue(null), "observer removal leaves game behavior intact");
            }
            finally { AppDomain.CurrentDomain.AssemblyResolve -= resolve; }
        }

        [Test("R07,integrity")]
        public static void OneIoJobRunsWithoutBlockingTheCallerAndCancellationSuppressesCallbacks()
        {
            using (var worker = new SingleFlightIo()) using (var started = new ManualResetEvent(false)) using (var release = new ManualResetEvent(false))
            {
                int applied = 0; var timer = Stopwatch.StartNew();
                A.True(worker.Run(cancel => { started.Set(); release.WaitOne(5000); cancel.ThrowIfCancellationRequested(); return 1; }, action => action(), _ => applied++, _ => applied++), "first accepted");
                A.True(timer.ElapsedMilliseconds < 500, "caller does not wait for simulated slow disk");
                A.True(started.WaitOne(5000), "worker started");
                A.False(worker.Run(cancel => 2, action => action(), _ => applied++, _ => applied++), "second job not queued");
                worker.Dispose(); release.Set();
                timer.Restart(); while (worker.Busy && timer.ElapsedMilliseconds < 5000) Thread.Sleep(5);
                A.False(worker.Busy, "canceled job ends"); A.Eq(0, applied, "closed UI receives no callback");
            }
        }

        [Test("R07,integrity")]
        public static void UiApplyFailureIsReportedAndDoesNotOccupyTheWorkerForever()
        {
            using (var worker = new SingleFlightIo()) using (var done = new ManualResetEvent(false))
            {
                Exception reported = null;
                worker.Run(c => 1, action => action(), value => { throw new InvalidOperationException("apply fixture"); }, error => { reported = error; done.Set(); });
                A.True(done.WaitOne(5000), "apply error reaches the failure callback");
                var wait = Stopwatch.StartNew(); while (worker.Busy && wait.ElapsedMilliseconds < 5000) Thread.Sleep(5);
                A.True(reported is InvalidOperationException, "original failure retained"); A.False(worker.Busy, "next poll can run");
            }
        }

        [Test("R07,R02,integrity")]
        public static void RealWindowStaysResponsiveDuringSlowHistoryAndReconnectWaitsForAFreshPoll()
        {
            using (var rig = new UiRig("async-window", 0))
            using (var entered = new ManualResetEvent(false)) using (var release = new ManualResetEvent(false))
            {
                Shell.Link.Schedule = new UpdateSchedule(DateTime.UtcNow.AddDays(1)); Shell.Link.UpdateHttp = new FakeHttp();
                try
                {
                    AtomicFile.FailureInjector = path => {
                        if (path.StartsWith(rig.Dir, StringComparison.OrdinalIgnoreCase) && path.EndsWith(".ndjson.pending.json", StringComparison.Ordinal))
                        { entered.Set(); release.WaitOne(10000); }
                        return null;
                    };
                    rig.Game.Say(1, "slow durable fixture", rig.Clock.Now);
                    rig.Form.StartTimer(); rig.Form.Tick();
                    A.True(entered.WaitOne(5000), "real background append reached disk boundary");
                    var elapsed = Stopwatch.StartNew(); rig.Form.Input.Text = "typing while disk waits"; System.Windows.Forms.Application.DoEvents();
                    A.True(elapsed.ElapsedMilliseconds < 1000, "native input remains responsive");
                    rig.Form.Reconnect(); Shell.Link.UpdateNotices();
                    A.Eq("reconnect-reading", rig.Form.Notices.Current.Key, "in-flight old poll cannot claim a fresh reconnect");
                    release.Set(); AtomicFile.FailureInjector = null;
                    Pump(rig, () => rig.Form.Notices.Current != null && rig.Form.Notices.Current.Key.StartsWith("reconnect-result:"));
                    A.True(rig.Host.Chat.Messages.Any(m => m.Body == "slow durable fixture"), "durable message applied to actual controls");
                    rig.Form.Input.Text = "START,\"휴식\""; rig.Form.DoSend();
                    A.Eq("", rig.Form.Input.Text, "accepted input clears immediately before worker I/O");
                    Pump(rig, () => rig.Host.Chat.Messages.Any(m => m.Body == "START,\"휴식\""));
                    A.Eq(1, rig.Host.Chat.Messages.Count(m => m.Body == "START,\"휴식\""), "own echo merges with optimistic row exactly once");
                    A.Eq(1, rig.Host.History.LoadTail(rig.Game.LobbyId, 20).Count(m => m.Body == "START,\"휴식\""), "one durable native echo");
                }
                finally { release.Set(); AtomicFile.FailureInjector = null; rig.Form.Close(); }
            }
        }

        private static void Pump(UiRig rig, Func<bool> until)
        {
            var timer = Stopwatch.StartNew();
            while (!until() && timer.ElapsedMilliseconds < 10000)
            {
                rig.Game.WriteStatus(rig.Clock.Now); rig.Game.WriteParticipants(); rig.Game.ProcessOutbox(rig.Clock.Now);
                rig.Form.Tick(); System.Windows.Forms.Application.DoEvents(); Thread.Sleep(10);
            }
            A.True(until(), "background poll completed within ten seconds");
        }

        [Test("R07,R01,integrity")]
        public static void PreparedMessagesAreDurableBeforeUiApplicationAndArchiveViewsStaySeparate()
        {
            var rig = new Rig("prepared-poll"); rig.Step(); rig.Game.Say(1, "background fixture", rig.Clock.Now);
            var prepared = rig.Chat.PreparePoll(rig.Chat.CapturePoll());
            A.False(rig.Chat.Messages.Any(m => m.Body == "background fixture"), "worker does not mutate visible state");
            A.True(rig.History.LoadTail(rig.Game.LobbyId, 20).Any(m => m.Body == "background fixture"), "durable before acknowledgement");
            rig.Chat.OpenArchived("other-room", "other"); rig.Chat.ApplyPrepared(prepared);
            A.True(rig.Chat.IsArchivedView, "user's newer view choice preserved");
            A.False(rig.Chat.Messages.Any(m => m.Body == "background fixture"), "active-room row never appears in archive");
            rig.Chat.CloseArchived(); A.True(rig.Chat.Messages.Any(m => m.Body == "background fixture"), "current history remains complete");
        }

        private sealed class SwitchingExchange : IGameExchange
        {
            public IGameExchange Inner; public Action Switch;
            public StatusSnapshot ReadStatus() { return Inner.ReadStatus(); }
            public List<ChatMessage> ReadNewMessages(string lobby)
            { var rows = Inner.ReadNewMessages(lobby); var swap = Switch; Switch = null; if (swap != null) swap(); return rows; }
            public void CommitRead(string lobby) { Inner.CommitRead(lobby); }
            public ParticipantsSnapshot ReadParticipants() { return Inner.ReadParticipants(); }
            public List<AppearanceRow> ReadAppearance() { return Inner.ReadAppearance(); }
            public void WriteSendRequest(string id, string lobby, string text, DateTime now) { Inner.WriteSendRequest(id, lobby, text, now); }
            public List<SendResultRow> ReadResults() { return Inner.ReadResults(); }
            public void WritePermit(IDictionary<string, object> permit, DateTime now) { Inner.WritePermit(permit, now); }
            public List<ChestLogRow> ReadChestLog() { return Inner.ReadChestLog(); }
        }

        [Test("R03,R07,integrity")]
        public static void GameAndRoomChangesDuringReadNeverApplyOldRowsToTheNewRoom()
        {
            var rig = new Rig("poll-context-swap"); rig.Step(); var oldRoom = rig.Game.LobbyId;
            var wrapper = new SwitchingExchange { Inner = rig.Exchange };
            var chat = new ChatService(wrapper, rig.History, rig.Clock, new EventBus(), rig.Prefs, rig.Docs); chat.Poll();
            rig.Game.Say(1, "old room durable row", rig.Clock.Now);
            wrapper.Switch = () => { rig.Game.LobbyId = "new-room"; rig.Game.GameSession = "new-game"; rig.Game.WriteStatus(rig.Clock.Now); rig.Game.WriteParticipants(); };
            var result = chat.PreparePoll(chat.CapturePoll()); A.True(result.Superseded, "generation and room change detected at worker boundary");
            chat.ApplyPrepared(result);
            A.False(chat.Messages.Any(m => m.Body == "old room durable row"), "superseded rows are never applied");
            A.True(rig.History.LoadTail(oldRoom, 20).Any(m => m.Body == "old room durable row"), "old room source is safely saved before acknowledgment");
            chat.ApplyPrepared(chat.PreparePoll(chat.CapturePoll()));
            A.Eq("new-room", chat.CurrentLobbyId, "new context loaded"); A.Eq(0, chat.Messages.Count, "new room stays free of previous rows");
        }

        [Test("R04,R07,integrity")]
        public static void PermitWriteFailureDoesNotBlockChatAndUncertainWritesAreNotRetried()
        {
            var rig = new Rig("permit-isolation"); rig.Step(); rig.Exchange.BackgroundWrites = true; rig.Exchange.UtcNow = () => rig.Clock.Now;
            rig.Exchange.WritePermit(new Dictionary<string, object>(), rig.Clock.Now); rig.Chat.Send("still sends");
            try
            {
                AtomicFile.FailureInjector = path => path.EndsWith(Exchange.PermitFile) ? new IOException("permit locked fixture") : null;
                rig.Exchange.DrainWrites(CancellationToken.None);
            }
            finally { AtomicFile.FailureInjector = null; }
            A.True(rig.Exchange.LastPermitError != null, "automation failure remains visible");
            A.Eq(1, Directory.GetFiles(Path.Combine(rig.Exchange.Folder, Exchange.OutboxDir), "*.json").Length, "independent send still published");
            rig.Game.Say(1, "still receives", rig.Clock.Now); rig.Chat.Poll(); A.True(rig.Chat.Messages.Any(m => m.Body == "still receives"), "chat receive continues");
            rig.Chat.Send("uncertain write");
            try
            {
                AtomicFile.FailureInjector = path => path.Contains(Exchange.OutboxDir) ? new IOException("send locked fixture") : null;
                rig.Exchange.DrainWrites(CancellationToken.None);
            }
            finally { AtomicFile.FailureInjector = null; }
            A.Eq(SendResultKind.Timeout, rig.Exchange.ReadResults().Single().Kind, "uncertain disk outcome is not a guaranteed rejection");
            rig.Exchange.DrainWrites(CancellationToken.None);
            A.Eq(1, Directory.GetFiles(Path.Combine(rig.Exchange.Folder, Exchange.OutboxDir), "*.json").Length, "no automatic resend after uncertain result");
        }

        [Test("R03,R07,integrity")]
        public static void QueuedWritesAreBoundedAndOldGameContextNeverWritesARequest()
        {
            var rig = new Rig("queued-send"); rig.Step(); rig.Exchange.BackgroundWrites = true; rig.Exchange.UtcNow = () => rig.Clock.Now;
            A.Eq(SendBlock.None, rig.Chat.Send("queued fixture"), "request queued");
            A.Eq(0, Directory.GetFiles(Path.Combine(rig.Exchange.Folder, Exchange.OutboxDir), "*.json").Length, "no UI-thread write");
            rig.Game.GameSession = "new-game"; rig.Game.WriteStatus(rig.Clock.Now);
            rig.Exchange.DrainWrites(CancellationToken.None);
            A.Eq(0, Directory.GetFiles(Path.Combine(rig.Exchange.Folder, Exchange.OutboxDir), "*.json").Length, "old generation never published");
            A.Eq(SendResultKind.Rejected, rig.Exchange.ReadResults().Single().Kind, "failure returned for original request");
            for (int i = 0; i < 16; i++) rig.Exchange.WriteSendRequest(Guid.NewGuid().ToString("N"), rig.Game.LobbyId, "fixture", rig.Clock.Now, rig.Game.GameSession);
            A.Throws<IOException>(() => rig.Exchange.WriteSendRequest(Guid.NewGuid().ToString("N"), rig.Game.LobbyId, "overflow", rig.Clock.Now, rig.Game.GameSession), "overflow explicit");
        }
    }
}
