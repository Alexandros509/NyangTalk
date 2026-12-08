using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using NyangTalk.App.Rendering;
using NyangTalk.Domain.Sending;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class ChatDeliveryRegressionTests
    {
        [Test("40-4,chat-delivery")]
        public static void NativeBubbleAndNetworkDiagnosticsStayDistinctAndDoNotStoreChatText()
        {
            var lines = new List<string>(); var trace = new SpeechTrace(lines.Add);
            var text = "START,\"휴식\"";
            trace.Bubble(text, true); trace.Bubble(text, true);
            A.Eq(1, lines.Count, "steady visible bubble logged once");
            A.True(lines[0].StartsWith("native-own-bubble key="), "local observation is explicitly distinct");
            A.False(lines.Any(l => l.Contains(text)), "chat text is absent from diagnostic lines");
            A.False(lines.Any(l => l.StartsWith("network-own-chat")), "bubble never invents a network receipt");
            trace.Network(text);
            A.True(lines[1].Contains(trace.Key(text)), "same text correlates across observation points");
            A.True(lines[1].StartsWith("network-own-chat"), "actual receipt has its own marker");
            trace.Bubble(null, false); trace.Bubble(text, true);
            A.Eq(3, lines.Count, "showing the same text again is observable");
        }

        [Test("40-4,privacy")]
        public static void DiagnosticKeysCannotBeReusedAcrossGameRuns()
        {
            var first = new SpeechTrace(line => { }); var second = new SpeechTrace(line => { });
            A.Eq(first.Key("ㅋㅋ"), first.Key("ㅋㅋ"), "correlation stays stable inside the same trace");
            A.False(first.Key("ㅋㅋ") == second.Key("ㅋㅋ"), "different game runs do not publish a stable dictionary hash");
        }

        [Test("40-4,50-7,chat-delivery")]
        public static void UppercaseQuotedKoreanAndLineBreaksSurviveSendReceiveAndHistory()
        {
            var rig = new Rig("chat-delivery-text"); rig.Step(); rig.Step();
            foreach (var text in new[] { "START", "휴식", "START,\"휴식\"", "첫 줄\n둘째 줄 😀 <b>문자</b>", "쉼표, 따옴표\" 역슬래시\\" })
            {
                A.Eq(SendBlock.None, rig.Chat.Send(text), "ordinary text accepted for the game to decide");
                rig.Step(); rig.Step();
                A.True(rig.Chat.Messages.Any(m => m.IsMine && m.Body == text), "my exact echo is recognized");
                A.False(rig.Chat.Outbox.Pending.Any(m => m.Text == text), "echo merges the pending request");
                int before = rig.Chat.Messages.Count;
                rig.Game.Say(0, text, rig.Clock.Now); rig.Game.Say(1, text, rig.Clock.Now); rig.Step();
                A.Eq(before + 2, rig.Chat.Messages.Count, "game-entered messages from me and others are both captured");
                A.Eq(text, rig.Chat.Messages.Last().Body, "received Unicode, quotes and line breaks are preserved");
            }
            var history = Path.Combine(rig.Dir, "history", rig.Game.LobbyId + ".ndjson");
            A.Eq(rig.Chat.Messages.Count, File.ReadAllLines(history).Length, "every received message reached saved history");
        }

        [Test("50-7,chat-delivery")]
        public static void CapitalizationFilterRefusalExplainsLocalBubbleAndNeverClaimsDelivery()
        {
            var rig = new Rig("chat-delivery-caps"); rig.Step(); rig.Step();
            rig.Game.FilterResult = "capitalization";
            rig.Chat.Send("START,\"휴식\""); rig.Step(); rig.Step();
            var message = rig.Chat.Outbox.Pending.Single();
            A.Eq(OutgoingState.NotDelivered, message.State, "filter refusal is not a successful delivery");
            A.False(rig.Chat.Messages.Any(m => m.Body == message.Text), "never invent an echo for blocked text");
            using (var measurer = new Measurer())
            foreach (var language in new[] { "ko", "en", "ja" })
            {
                rig.Prefs.Settings.Set("ui.language", language);
                var style = RenderStyle.From(rig.Prefs.Settings, rig.Prefs.Colors, rig.Prefs.NameMode);
                var row = new ChatLayout(measurer).OutgoingRow(message, 500, style);
                var status = row.Parts.Single(p => p.Kind == PartKind.Status).Text;
                A.True(status.Contains(style.L("send.filteredCaps")), "specific capitalization guidance: " + language);
                A.True(status.Contains(style.L("send.filtered")), "native local-bubble distinction: " + language);
            }
        }
    }
}
