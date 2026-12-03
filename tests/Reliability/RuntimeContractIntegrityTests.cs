using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CSharp;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class RuntimeContractIntegrityTests
    {
        [Test("R06,R08,integrity")]
        public static void StructuredEmoteCallbacksAndRuntimeSignaturesMatchTheGameContract()
        {
            var path = Path.Combine(Ctx.NewDir("runtime-contract"), "ContractFixture" + Guid.NewGuid().ToString("N") + ".dll");
            const string fixture = @"
namespace Steamworks { public struct CSteamID { public ulong m_SteamID; } }
namespace BongoCat.Multiplayer {
 public sealed class SteamMultiplayer {
  public sealed class Bus<T> { public System.Collections.Generic.List<System.Action<Steamworks.CSteamID,T>> _globalCallbacks = new System.Collections.Generic.List<System.Action<Steamworks.CSteamID,T>>(); }
  public struct EmoteMessage { public int ItemId; }
  public Bus<string> OnChatReceived = new Bus<string>(); public Bus<EmoteMessage> OnEmoteReceived = new Bus<EmoteMessage>();
 }
}
public class Base<T> { public static T Instance; }
public sealed class Derived : Base<Derived> { public string Call(int n) { return ""wrong""; } public string Call(string n) { return n; } }
public sealed class Receiver {
 public int Last; public void Chat<TId>(TId id,string text) { }
 public void Emote<TId,TValue>(TId id,TValue value) { Last=(int)value.GetType().GetField(""ItemId"").GetValue(value); }
} ";
            using (var compiler = new CSharpCodeProvider())
            {
                var options = new CompilerParameters { GenerateExecutable = false, OutputAssembly = path };
                options.ReferencedAssemblies.Add("System.Core.dll"); options.ReferencedAssemblies.Add(typeof(ContractFile).Assembly.Location);
                var built = compiler.CompileAssemblyFromSource(options, File.ReadAllText(Path.Combine(Ctx.Root, "src", "Plugin", "ContractRuntime.cs")), fixture);
                A.False(built.Errors.HasErrors, string.Join("; ", built.Errors.Cast<CompilerError>().Select(e => e.ErrorText)));
            }
            var assembly = Assembly.LoadFrom(path);
            var source = ContractFile.Parse(File.ReadAllText(Path.Combine(Ctx.Root, "src", "Shared", "contract.json")));
            var ids = new[] { "mp.chatBus", "mp.emoteBus", "emote.message", "emote.itemId", "bus.global" };
            var contract = new ContractFile { Entries = source.Entries.Where(e => ids.Contains(e.Id)).ToList() };
            A.Eq(5, contract.Entries.Count, "all current emote contract members present");
            contract.Entries.Add(new ContractEntry { Id = "fixture.call", Area = "ChatReceive", Assembly = "", Types = new List<string> { "Derived" }, Names = new List<string> { "Call" }, Kind = "method", Returns = "System.String", Params = new List<string> { "System.String" } });
            contract.Entries.Add(new ContractEntry { Id = "fixture.singleton", Area = "ChatReceive", Assembly = "", Types = new List<string> { "Derived" }, Names = new List<string> { "Instance" }, Kind = "field", Returns = "!0", Static = true, Inherited = true });
            foreach (var entry in contract.Entries) entry.Assembly = assembly.GetName().Name;
            var type = assembly.GetType("NyangTalk.GameLink.ContractRuntime"); var runtime = Activator.CreateInstance(type, contract);
            type.GetMethod("ResolveAll").Invoke(runtime, null);
            A.Eq(0, ((IList)type.GetField("Missing").GetValue(runtime)).Count, "runtime validates structured bus, generics and inherited singleton");
            var mp = Activator.CreateInstance(assembly.GetType("BongoCat.Multiplayer.SteamMultiplayer"));
            var get = type.GetMethod("Get"); var emoteBus = get.Invoke(runtime, new[] { (object)"mp.emoteBus", mp });
            var callbacks = (IList)get.Invoke(runtime, new[] { (object)"bus.global", emoteBus });
            var receiver = Activator.CreateInstance(assembly.GetType("Receiver")); var idType = assembly.GetType("Steamworks.CSteamID");
            var valueType = assembly.GetType("BongoCat.Multiplayer.SteamMultiplayer+EmoteMessage");
            var callback = (Delegate)type.GetMethod("MakeAction").Invoke(null, new[] { receiver, "Emote", idType, valueType });
            var chat = (Delegate)type.GetMethod("MakeAction").Invoke(null, new[] { receiver, "Chat", idType, typeof(string) });
            var chatList = (IList)get.Invoke(runtime, new[] { (object)"bus.global", get.Invoke(runtime, new[] { (object)"mp.chatBus", mp }) });
            using (var subscription = new BusSubscription())
            {
                subscription.Rebind(mp, chatList, callbacks, chat, callback);
                var value = Activator.CreateInstance(valueType); valueType.GetField("ItemId").SetValue(value, 491);
                ((Delegate)callbacks[0]).DynamicInvoke(Activator.CreateInstance(idType), value);
                A.Eq(491, (int)receiver.GetType().GetField("Last").GetValue(receiver), "typed game emote dispatch reaches the callback");
            }
            var call = type.GetMethod("Call");
            A.Eq("right", (string)call.Invoke(runtime, new object[] { "fixture.call", Activator.CreateInstance(assembly.GetType("Derived")), new object[] { "right" } }), "exact overload chosen");
            contract.Get("emote.itemId").Returns = "System.String"; type.GetMethod("ResolveAll").Invoke(runtime, null);
            A.False((bool)type.GetMethod("Has").Invoke(runtime, new object[] { "emote.itemId" }), "changed signature cannot reuse an old resolved member");
            A.False(((Dictionary<string, bool>)type.GetField("Areas").GetValue(runtime))["ChatReceive"], "shape mismatch is visibly unavailable");
        }
    }
}
