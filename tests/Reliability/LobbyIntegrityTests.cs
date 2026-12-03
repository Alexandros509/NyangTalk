using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CSharp;
using NyangTalk.Shared;

namespace NyangTalk.Tests
{
    public static class LobbyIntegrityTests
    {
        [Test("UX,lobby,authentication")]
        public static void CommandsBindAllContextAndCannotReplayAfterRoomChange()
        {
            var now = DateTime.UtcNow; var key = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
            string id = Guid.NewGuid().ToString("N");
            var request = LobbyWire.Request(id, "resolve", "game-a", "room-a", "AbCd9", null, null, now, key);
            Dictionary<string, object> parsed;
            Func<Dictionary<string, object>, byte[]> bytes = d => Encoding.UTF8.GetBytes(Json.Write(d));
            foreach (var field in new[] { "action", "game_session", "expected_lobby", "code", "target_id", "resolution_id", "expires_utc", "created_utc" })
            {
                var changed = new Dictionary<string, object>(request); changed[field] = "tampered";
                A.Eq("invalid", LobbyWire.Verify(bytes(changed), key, id, "game-a", "room-a", now, new RequestLedger(), out parsed), field + " is authenticated");
            }
            A.Eq("room-changed", LobbyWire.Verify(bytes(request), key, id, "game-a", "room-b", now, new RequestLedger(), out parsed), "source room bound");
            A.Eq("game-changed", LobbyWire.Verify(bytes(request), key, id, "game-b", "room-a", now, new RequestLedger(), out parsed), "game run bound");
            A.Eq("expired", LobbyWire.Verify(bytes(request), key, id, "game-a", "room-a", now.AddMinutes(1), new RequestLedger(), out parsed), "expired request refused");
            var ledger = new RequestLedger();
            A.Eq<string>(null, LobbyWire.Verify(bytes(request), key, id, "game-a", "room-a", now, ledger, out parsed), "valid request");
            A.Eq("duplicate", LobbyWire.Verify(bytes(request), key, id, "game-a", "room-b", now, ledger, out parsed), "a duplicate after a successful switch cannot replace its result");
            A.Eq("invalid", LobbyWire.Verify(new byte[] { 0xff }, key, id, "game-a", "room-a", now, new RequestLedger(), out parsed), "malformed UTF-8");
        }

        private static Assembly _fixture;
        private static void Native(string scenario)
        {
            if (_fixture == null)
            {
                var path = Path.Combine(Ctx.NewDir("native-lobby"), "LobbyFixture" + Guid.NewGuid().ToString("N") + ".dll");
                using (var compiler = new CSharpCodeProvider())
                {
                    var options = new CompilerParameters { GenerateExecutable = false, OutputAssembly = path };
                    options.ReferencedAssemblies.Add("System.Core.dll"); options.ReferencedAssemblies.Add(typeof(ContractFile).Assembly.Location);
                    var built = compiler.CompileAssemblyFromSource(options, File.ReadAllText(Path.Combine(Ctx.Root, "src", "Plugin", "ContractRuntime.cs")), File.ReadAllText(Path.Combine(Ctx.Root, "src", "Plugin", "LobbyRuntime.cs")), Fixture);
                    A.False(built.Errors.HasErrors, string.Join("; ", built.Errors.Cast<CompilerError>().Select(e => e.ErrorText)));
                }
                _fixture = Assembly.LoadFrom(path);
            }
            var source = ContractFile.Parse(File.ReadAllText(Path.Combine(Ctx.Root, "src", "Shared", "contract.json")));
            var extra = new[] { "lobby.current", "lobby.isValid", "lobby.steamId", "steamid.value", "lobby.memberCount", "lobby.name" };
            var contract = new ContractFile { Entries = source.Entries.Where(e => e.Area == "LobbyControl" || extra.Contains(e.Id)).ToList() };
            foreach (var entry in contract.Entries) entry.Assembly = _fixture.GetName().Name;
            _fixture.GetType("Driver").GetMethod("Run").Invoke(null, new object[] { contract, scenario });
        }
        [Test("UX,lobby,native")]
        public static void NativeLookupDoesNotLeaveOrJoinAndRequiresProof() { Native("proof"); }
        [Test("UX,lobby,native")]
        public static void NativeJoinAndLeaveWaitForActualStateAndRejectLateCallbacks() { Native("success"); }
        [Test("UX,lobby,native")]
        public static void NativeFullClosedDeniedAndChangedRoomsNeverReportFalseSuccess() { Native("failure"); }

        private const string Fixture = @"
namespace Steamworks {
 public struct CSteamID { public ulong m_SteamID; }
 public enum ELobbyComparison { k_ELobbyComparisonEqual }
 public enum ELobbyDistanceFilter { k_ELobbyDistanceFilterWorldwide }
 public enum EChatRoomEnterResponse { k_EChatRoomEnterResponseSuccess=1, k_EChatRoomEnterResponseNotAllowed=2, k_EChatRoomEnterResponseDoesntExist=5, k_EChatRoomEnterResponseFull=4 }
}
namespace BongoCat { public static class BaseConverter { public static ulong DecodeFromBase59(string code) { return code == ""FALLBACK"" ? 2UL : 0UL; } } }
namespace Heathen.SteamworksIntegration {
 public class LobbyEnter { public Steamworks.EChatRoomEnterResponse Response { get; set; } }
 public class LobbyData {
  public static LobbyData Current; public static LobbyData Destination;
  public static int Leaves, Joins; public static System.Action<LobbyEnter,bool> Pending;
  public ulong Id; public bool Full {get;set;} public bool IsClosedLobby {get;set;}
  public bool IsValid {get{return Id!=0;}} public string Name {get{return ""fixture"";}} public int MemberCount {get;set;}
  public Steamworks.CSteamID SteamId {get{return new Steamworks.CSteamID {m_SteamID=Id};}}
  public static implicit operator LobbyData(ulong id) {return Destination!=null && Destination.Id==id ? Destination : new LobbyData {Id=id};}
  public void Join(System.Action<LobbyEnter,bool> callback) {Joins++; Pending=callback;}
  public void Leave() {Leaves++; Current=null;}
 }
}
namespace Heathen.SteamworksIntegration.API {
 public static class Matchmaking { public static class Client {
  public static System.Action<Heathen.SteamworksIntegration.LobbyData[],bool> Lookup;
  public static string Code;
  public static void AddRequestLobbyListStringFilter(string key,string value,Steamworks.ELobbyComparison compare) {if(key!=""LOBBYCODE"")throw new System.Exception(""bad key"");Code=value;}
  public static void AddRequestLobbyListDistanceFilter(Steamworks.ELobbyDistanceFilter value) {}
  public static void RequestLobbyList(System.Action<Heathen.SteamworksIntegration.LobbyData[],bool> callback) {Lookup=callback;}
  public static bool RequestLobbyData(Heathen.SteamworksIntegration.LobbyData lobby) {return true;}
 } }
}
public static class Driver {
 static void Check(bool value,string text) {if(!value)throw new System.Exception(text);}
 static System.Collections.Generic.Dictionary<string,object> Request(string id,string action,string source,string code,string proof=null) {
  return new System.Collections.Generic.Dictionary<string,object> {{""request_id"",id},{""action"",action},{""expected_lobby"",source},{""code"",code},{""target_id"",""2""},{""resolution_id"",proof}};
 }
 public static void Run(NyangTalk.Shared.ContractFile contract,string scenario) {
  var c=new NyangTalk.GameLink.ContractRuntime(contract);c.ResolveAll();Check(c.Missing.Count==0,""fixture matches all runtime signatures"");
  var old=new Heathen.SteamworksIntegration.LobbyData {Id=1,MemberCount=1};
  var target=new Heathen.SteamworksIntegration.LobbyData {Id=2,MemberCount=1};
  Heathen.SteamworksIntegration.LobbyData.Current=old;Heathen.SteamworksIntegration.LobbyData.Destination=target;
  Heathen.SteamworksIntegration.LobbyData.Leaves=Heathen.SteamworksIntegration.LobbyData.Joins=0;
  var log=new System.Collections.Generic.List<System.Collections.Generic.Dictionary<string,object>>();
  var now=System.DateTime.UtcNow;
  var r=new NyangTalk.GameLink.LobbyRuntime(c,()=>Heathen.SteamworksIntegration.LobbyData.Current,""game"",d=>log.Add(d));
  var resolve=Request(""proof"",""resolve"",""1"",""AbCd9""); r.Begin(resolve,now);
  var lookup=Heathen.SteamworksIntegration.API.Matchmaking.Client.Lookup;
  lookup(new[]{target},false);r.Tick(now);
  Check((string)log[0][""result""]==""resolved"",""read-only resolution"");
  Check(Heathen.SteamworksIntegration.LobbyData.Leaves==0 && Heathen.SteamworksIntegration.LobbyData.Joins==0,""lookup must never move the user"");
  Check(Heathen.SteamworksIntegration.API.Matchmaking.Client.Code==""AbCd9"",""code preserves case"");
  if(scenario==""proof"") {
   r.Begin(Request(""mismatch"",""join"",""1"",""CHANGED"",""proof""),now);
   Check((string)log[1][""reason""]==""expired"",""proof bound to exact code"");
   r.Begin(Request(""missing"",""join"",""1"",""AbCd9"",""absent""),now);
   Check(Heathen.SteamworksIntegration.LobbyData.Leaves==0,""unproven join cannot leave"");
   r.Begin(Request(""new"",""resolve"",""1"",""FALLBACK""),now);
   var fresh=Heathen.SteamworksIntegration.API.Matchmaking.Client.Lookup;
   lookup(new[]{target},false);Check(log.Count==3,""late lookup ignored"");
   fresh(new Heathen.SteamworksIntegration.LobbyData[0],false);r.Tick(now);
   Check((string)log[3][""result""]==""resolved"",""native Base59 fallback resolves without creating a lobby"");
  } else if(scenario==""success"") {
   r.Begin(Request(""join"",""join"",""1"",""AbCd9"",""proof""),now);
   Check(Heathen.SteamworksIntegration.LobbyData.Leaves==1 && Heathen.SteamworksIntegration.LobbyData.Joins==1,""exactly one native leave and join"");
   var enter=Heathen.SteamworksIntegration.LobbyData.Pending;
   enter(new Heathen.SteamworksIntegration.LobbyEnter {Response=Steamworks.EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess},false);
   r.Tick(now);Check(log.Count==1,""callback alone does not prove current lobby"");
   Heathen.SteamworksIntegration.LobbyData.Current=target;r.Tick(now);Check((string)log[1][""result""]==""completed"",""actual target confirms success"");
   r.Begin(Request(""leave"",""leave"",""2"",""""),now);r.Tick(now);Check((string)log[2][""result""]==""completed"",""observed outside confirms leave"");
   enter(new Heathen.SteamworksIntegration.LobbyEnter {Response=Steamworks.EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess},false);Check(log.Count==3,""late enter cannot complete a later request"");
  } else {
   target.Full=true;r.Begin(Request(""full"",""join"",""1"",""AbCd9"",""proof""),now);Check((string)log[1][""reason""]==""full"",""full diagnosed before leaving"");
   target.Full=false;target.IsClosedLobby=true;r.Begin(Request(""closed"",""join"",""1"",""AbCd9"",""proof""),now);Check(Heathen.SteamworksIntegration.LobbyData.Leaves==0,""closed target keeps current room"");
   target.IsClosedLobby=false;Heathen.SteamworksIntegration.LobbyData.Current=new Heathen.SteamworksIntegration.LobbyData {Id=3};
   r.Begin(Request(""changed"",""join"",""1"",""AbCd9"",""proof""),now);Check((string)log[3][""reason""]==""room-changed"",""changed source refuses mutation"");
   Heathen.SteamworksIntegration.LobbyData.Current=old;r.Begin(Request(""denied"",""join"",""1"",""AbCd9"",""proof""),now);
   Heathen.SteamworksIntegration.LobbyData.Pending(new Heathen.SteamworksIntegration.LobbyEnter {Response=Steamworks.EChatRoomEnterResponse.k_EChatRoomEnterResponseNotAllowed},false);
   Check((string)log[4][""reason""]==""entry-denied"" && Heathen.SteamworksIntegration.LobbyData.Current==null,""failure after leaving stays outside without automatic return"");
   Heathen.SteamworksIntegration.LobbyData.Current=old;r.Begin(Request(""immediate-exit"",""join"",""1"",""AbCd9"",""proof""),now);
   Heathen.SteamworksIntegration.LobbyData.Pending(new Heathen.SteamworksIntegration.LobbyEnter {Response=Steamworks.EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess},false);
   r.Tick(now.AddSeconds(30));Check((string)log[5][""result""]==""unknown"",""native success followed by immediate exit is not success"");
  }
  r.Dispose();
 }
}";
    }
}
