#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.Protocol;
using R = DarkwoodMultiplayerFramework.DarkwoodAdapter.DarkwoodAdapterRuntime;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        internal static readonly Harmony Patcher = new Harmony(Plugin.Id);
        internal static ManualLogSource Log;
        internal static int Count;
        internal const string NetVersion = BuildIdentity.Version;
        static Type RT => typeof(R);
        static Type Adapter(string name) => RT.Assembly.GetType(RT.Namespace + "." + name, true);
        static R Game => R.Instance;
        static float Now => Time.realtimeSinceStartup;
        static readonly Dictionary<string,float> warnings = new Dictionary<string,float>();
        internal static void Warning(string place, Exception e)
        {
            if (warnings.TryGetValue(place, out float until) && Now < until) return;
            warnings[place] = Now + 10;
            Log.LogWarning("[Together] " + place + " " + e);
        }
        static void Hook(Type owner, string name, string before=null, string after=null, string rewrite=null,
                         Type[] args=null, string final=null)
        {
            var method = AccessTools.Method(owner, name, args);
            if (method == null) throw new MissingMethodException(owner.FullName, name);
            Patch(method, before, after, rewrite, final);
        }
        static void Patch(MethodBase method, string before=null, string after=null, string rewrite=null, string final=null)
        {
            if (method == null) throw new MissingMethodException();
            HarmonyMethod H(string name) => name == null ? null : new HarmonyMethod(
                AccessTools.DeclaredMethod(typeof(Fix), name) ?? throw new MissingMethodException(name));
            Patcher.Patch(method, H(before), H(after), H(rewrite), H(final), null);
            Count++;
        }
        static object Read(object target, string field) =>
            AccessTools.Field(target as Type ?? target.GetType(), field).GetValue(target is Type ? null : target);
        static void Write(object target, string field, object value) =>
            AccessTools.Field(target as Type ?? target.GetType(), field).SetValue(target is Type ? null : target, value);
        static object Invoke(object target, string name, params object[] args) =>
            AccessTools.Method(target as Type ?? target.GetType(), name).Invoke(target is Type ? null : target, args);
        static T Property<T>(object target, string name) =>
            (T)AccessTools.Property(target as Type ?? target.GetType(), name).GetValue(target is Type ? null : target, null);
        static readonly AccessTools.FieldRef<R, HostHandshakeSession> Host = AccessTools.FieldRefAccess<R, HostHandshakeSession>("hostSession");
        static readonly AccessTools.FieldRef<R, ClientHandshakeSession> Client = AccessTools.FieldRefAccess<R, ClientHandshakeSession>("clientSession");
        static readonly AccessTools.FieldRef<R, HashSet<int>> Live = AccessTools.FieldRefAccess<R, HashSet<int>>("readyPeers");
        static readonly AccessTools.FieldRef<R, DarkwoodEntityReplication> World = AccessTools.FieldRefAccess<R, DarkwoodEntityReplication>("replication");
        static readonly HashSet<int> Connected = new HashSet<int>();
        static readonly Dictionary<int,float> lastPing = new Dictionary<int,float>();
        static bool Playing => Game && Game.State == ConnectionState.Ready && !Core.loadingGame && Player.Instance;
        static bool Hosting => Game && Game.IsHost && Host(Game) != null;
        static bool Visiting => Game && Game.IsClient && Game.HandshakeComplete;
        static void InstallCore()
        {
            Hook(RT,"Update",nameof(EndPlayerStep));
            Hook(RT,"OnHostMessage",nameof(FromGuest));
            Hook(RT,"OnClientMessage",nameof(FromHost));
            Hook(RT,"OnPeerAccepted",after:nameof(Arrive));
            Hook(RT,"BroadcastFlagChanged",nameof(ReportHideoutChange),args:new[]{typeof(string),typeof(bool)});
            Hook(RT,"OnPeerDisconnected",nameof(Leave));
            Hook(RT,"StopNetwork",nameof(Reset));
            Hook(typeof(CamMain),"FixedUpdate",rewrite:nameof(GuardView));
            InstallScheduling();
            InstallLoadGrid();
            Hook(RT,"WaitForRegistryThenReady",after:nameof(ScopeClientScan));
            Hook(RT,"OnHandshakeFailed",nameof(ReportDisconnect));
        }
        // WhereAmI first clears all three flags and then sets the current
        // one. Do not tell every guest the host left and re-entered the
        // same house on each check. Keep ordered catch-up during loading.
        static readonly string[] hideouts={"player_inFirstHideout","player_inSecondHideout","player_inThirdHideout"};
        static int changedHomes,activeHomes;
        static bool sendingHomes;
        static readonly Dictionary<string,(bool value,float sent)> hideoutUpdates = new();
        static bool ReportHideoutChange(string __0,bool __1)
        {
            if(sendingHomes || !Hosting || !Playing || Game.ReadyPeerCount==0)return true;
            int index=Array.IndexOf(hideouts,__0);
            if(index<0)return true;
            int mask=1<<index;
            changedHomes|=mask;
            activeHomes=__1?activeHomes|mask:activeHomes&~mask;
            return false;
        }
        static void PublishHideouts()
        {
            int dirty=changedHomes;
            changedHomes=0;
            if(dirty==0 || !Hosting)return;
            sendingHomes=true;
            try
            {
                float now=Now;
                for(int i=0;i<hideouts.Length;i++)
                {
                    if((dirty&(1<<i))==0)continue;
                    string key=hideouts[i];
                    bool value=(activeHomes&(1<<i))!=0;
                    if(hideoutUpdates.TryGetValue(key,out var old) && old.value==value && now-old.sent<5f)continue;
                    Game.BroadcastFlagChanged(key,value);
                    hideoutUpdates[key]=(value,now);
                }
            }
            finally { sendingHomes=false; }
        }
        static void Arrive(int __0) { hideoutUpdates.Clear(); Connected.Add(__0); PeerArrived(__0); }
        static void Leave(int __0)
        {
            pingWindows.Remove(__0);
            CloseBooks(__0); EndBulk(__0);
            Connected.Remove(__0);
            lastPing.Remove(__0);
            PeerLeft(__0);
        }
        static void Reset()
        {
            ClearTracker();
            ClearPlayerStep();
            hideoutUpdates.Clear();
            changedHomes=activeHomes=0;
            LiveEscape.Release();
            EndBooks(); ClearJoin(); sending.Clear(); Connected.Clear(); lastPing.Clear(); samples.Clear();
            nextPing = 0; lastPong = 0; pingMs = -1; joinAt = 0;
            pingWindows.Clear(); lastFrameAt=0; probeFramePeak=0;
            tip = ""; lastState = ConnectionState.Disconnected;
            ClearCaptiveSpeech();
            OnClosed();
            ClearMorningClock();
        }
        // Use a distinct frame signature on the reliable channel after handshake completion.
        const uint Marker = 0x31435444;
        enum Op : byte
        {
            Bench=113,
            Ping=1, Pong, Lobby=10, Register, Launch, Spawn, Arrived, Release, Scene, ExitStage, Movie,
            Trade=30, Stock, TradeResult, Order, Confirm, EndTrade, KeepTrade, Fuel=40, FuelState, FuelGrant, FuelPaid, CutWood, AskFuel, CutGrant, CutDone, Trap=50, TrapState, TrapAck, TrapUse, TrapEvent, TrapList, TrapDisarm, TrapPermit, TrapEnd, Story=60, StoryState, RoomView, LiftBoard, PitView, PitHit,
            GetBook=70, BookStart, BookRow, BookEnd, BookSave, BookAck, ObjectKey, Reserve, Permit, Relinquish,
            Voice=85, Noise, HelloVoice, RadioNames, Barrier=91, Throw, Growth, Presence, SceneRequest, GatherNotice, Checkpoint=98, CheckpointHold, UnlockDoor, Aid, DownRound=103, DownDamage, HitPlayer, FireRay, UnarmedSwing,
            MorningKnockout=108, ContactSound=109, MorningStatus=110, HideoutExit=111, CaptiveSpeech=112
        }
        static byte[] Pack(Op kind, Action<BinaryWriter> write)
        {
            using var buf = new MemoryStream();
            using var w = new BinaryWriter(buf);
            w.Write(Marker); w.Write((byte)kind); write?.Invoke(w);
            if (buf.Length > 160000) throw new InvalidDataException("Message too large");
            return buf.ToArray();
        }
        static bool Send(int peer, Op op, Action<BinaryWriter> body=null)
        {
            try
            {
                if (op==Op.Voice && CoopRooms.QueueFor(peer) is SteamLink link)
                {
                    Guid session=VoiceRoom(peer);
                    return session!=Guid.Empty && link.TrySpeech(session,Pack(op,body));
                }
                if (peer == 0 && Visiting) Client(Game).Send(ProtocolMessageType.RoomStatus,Pack(op,body));
                else if (peer > 0 && Hosting && Connected.Contains(peer)) Host(Game).SendMessage(peer,ProtocolMessageType.RoomStatus,Pack(op,body));
                else return false;
                return true;
            }
            catch(Exception e) { Warning("Sending "+op,e); return false; }
        }
        static Guid VoiceRoom(int peer)
        {
            if(!AudioSession)return Guid.Empty;
            if(peer==0 && Visiting)return Client(Game).HostSessionId;
            if(peer>0 && Hosting && Connected.Contains(peer))return Host(Game).SessionId;
            return Guid.Empty;
        }
        internal static bool ReceiveSteamVoice(int peer,SteamLink source,byte[] data)
        {
            if(data.Length<25+13+Speech.Size || data.Length>25+13+Speech.Size+2+MaxChannels*4 ||
                !ReferenceEquals(CoopRooms.QueueFor(peer),source) ||
                BitConverter.ToUInt32(data,20)!=Marker || data[24]!=(byte)Op.Voice)return false;
            var session=VoiceRoom(peer);
            if(session==Guid.Empty)return false;
            var id=session.ToByteArray();
            for(int i=0;i<id.Length;i++)if(data[4+i]!=id[i])return false;
            try
            {
                using var reader=new BinaryReader(new MemoryStream(data,25,data.Length-25,false));
                SoundPacket(peer,Op.Voice,reader);
                return true;
            }
            catch(Exception e){Warning("Receiving room voice",e);return false;}
        }
        static void Broadcast(Op op, Action<BinaryWriter> body, bool includeLobby=false)
        {
            if (!Hosting) return;
            foreach(int peer in (includeLobby ? Connected : Live(Game)).ToArray()) Send(peer,op,body);
        }
        static bool FromGuest(int __0, ProtocolEnvelope __1) => Receive(__0,__1);
        static bool FromHost(ProtocolEnvelope __0) => Receive(0,__0);
        static bool Receive(int peer, ProtocolEnvelope env)
        {
            var data = env.Payload;
            if (env.MessageType != ProtocolMessageType.RoomStatus || data == null || data.Length < 5 ||
                BitConverter.ToUInt32(data,0) != Marker) return true;
            if (data.Length > 160000 || (peer == 0 ? !Visiting : !Hosting || !Connected.Contains(peer))) return false;
            var op = (Op)data[4];
            try
            {
                using var f = new BinaryReader(new MemoryStream(data,5,data.Length-5,false));
                if (op == Op.Ping && peer > 0)
                {
                    int id=f.ReadInt32();
                    if (lastPing.TryGetValue(peer,out float last) && Now-last < .25f) return false;
                    lastPing[peer]=Now;
                    Send(peer,Op.Pong,w=>w.Write(id));
                    if(f.BaseStream.Length-f.BaseStream.Position==8)
                        SampleTrip(peer,f.ReadInt32(),f.ReadInt32());
                }
                else if (op == Op.Pong && peer == 0)
                {
                    int id=f.ReadInt32();
                    if (samples.TryGetValue(id,out float t))
                    {
                        lastPong=Now; pingMs=Mathf.RoundToInt((lastPong-t)*1000); samples.Remove(id);
                        SampleTrip(0,pingMs,0);
                    }
                }
                else if ((byte)op>=10 && (byte)op<30) RoomPacket(peer,op,f);
                else if ((byte)op>=70 && (byte)op<80 && (peer==0 || Live(Game).Contains(peer))) BookPacket(peer,op,f);
                else if (op==Op.HelloVoice || op==Op.RadioNames) RadioDirectory(peer,op,f);
                else if (op==Op.Voice || op==Op.Noise) SoundPacket(peer,op,f);
                else if (Playing && (peer==0 || Live(Game).Contains(peer))) WorldPacket(peer,op,f);
            }
            catch (Exception e) { Warning("Receiving "+op,e); }
            return false;
        }
        static readonly Dictionary<int,float> samples = new Dictionary<int,float>();
        static float nextPing, lastPong, joinAt, tipEnd;
        static int nextId, pingMs=-1;
        static string tip="";
        static ConnectionState lastState;
        static void Tip(string text, float seconds=4f) { tip=text; tipEnd=Now+seconds; Log.LogInfo("[Together] "+text); }
        static void NetworkFrame()
        {
            PublishHideouts();
            try{TickMorning();}catch(Exception ex){Warning("Morning clock",ex);}
            if (Game.State != lastState)
            {
                hideoutUpdates.Clear();
                lastState=Game.State;
                if (joinAt==0) joinAt=Now;
                Log.LogInfo($"[Together] {Game.CurrentScene} {lastState} at {Now-joinAt:F2}s since connection");
            }
            try{WatchConnection();}catch(Exception ex){Warning("Checking co-op state",ex);}
            if (Visiting && Now>=nextPing)
            {
                nextPing=Now+1.2f;
                var id=++nextId;
                samples.Remove(id-8); samples[id]=Now;
                Send(0,Op.Ping,w=>{ w.Write(id);w.Write(pingMs);w.Write(probeFramePeak); });
                probeFramePeak=0;
            }
        }
        static string ConnectionStatus()
        {
            if(!Visiting)return "";
            string detail=InLobby?"":Game.State!=ConnectionState.Ready?Game.StateDisplay:
                Core.Paused && (bool)Read(Game,"ownsPause")?"Host paused":stall;
            string line=ControlGuide.ShowPing.Value?Translate(ConnectionLabel):"";
            if(!string.IsNullOrEmpty(detail))line+=(line.Length==0?"":"  ·  ")+Translate(detail);
            return line;
        }
    }
}
