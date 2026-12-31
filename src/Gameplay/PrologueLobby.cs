#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        enum Stage:byte { Lounge, Preparing, Intro, Play }
        sealed class Member
        {
            public string Name;
            public bool Ready, Requested, Loaded, Arrived;
        }
        sealed class Lobby
        {
            public readonly SortedDictionary<int,Member> Party=new SortedDictionary<int,Member>();
            public string Name;
            public int Capacity,Target,Transmitting;
            public bool ExitRequested,Skipping;
            public string PendingMovie;
            public float SkipBefore;
            public readonly HashSet<int> Deferred=new HashSet<int>();
            public bool Host, NeedRegistration, Dirty, Held, Open, Abandoned, Started, SentArrival, Fade;
            public Stage Phase;
            public float Since;
            public WorldGenerator Generator;
            public int Guests=>Party.Count-1;
            public bool CanBegin => Phase==Stage.Lounge && Party.Count>=Target &&
                Party.Values.All(m=>m.Ready && m.Requested && !string.IsNullOrEmpty(m.Name));
        }
        static Lobby room;
        static CoopMenu Menu => CoopMenu.instance;
        internal static bool InLobby => room != null && room.Phase < Stage.Play;
        static bool postponing;
        static bool earlyHost;
        static int enterCount;
        static float nextLobbyUpdate;
        static void InstallLobby()
        {
            Hook(typeof(UI),"initNewGame",after:nameof(DeferNew));
            Hook(RT,"PrepareSave",nameof(QueueGuest));
            Hook(RT,"StartHost",nameof(StartingServer),nameof(ServerStarted));
            Hook(typeof(WorldGenerator),"tweenLoading",nameof(WaitBeforeIntro));
            Hook(typeof(WorldGenerator),"activatePlayer",nameof(ContinueIntro));
            Hook(RT,"OnDownloadedSaveFinished",after:nameof(HoldGuest));
            Hook(typeof(DreamTransition),"skip",nameof(SkipStoryMovie));
        }
        internal static void ExplainConnection(ref string __0)
        {
            if(!Game || string.IsNullOrEmpty(Game.SessionError) || string.IsNullOrEmpty(__0))return;
            string code=Game.SessionError;
            if(__0=="Connecting to host" && !CoopRooms.Busy && !CoopRooms.Active)
            { __0="Connection failed";return; }
            string shown=__0.TrimEnd('…','.',' ');
            if(shown.Length==0 || !code.StartsWith(shown,StringComparison.Ordinal))return;
            if(code.StartsWith("TRANSPORT_DISCONNECTED",StringComparison.Ordinal))
                __0="Disconnected. Check that the room is still open.";
            else if(code.StartsWith("INCOMPATIBLE_",StringComparison.Ordinal) || code.StartsWith("BUILD_",StringComparison.Ordinal) || code.StartsWith("VERSION_",StringComparison.Ordinal))
                __0="Match the game, co-op mod and patch versions.";
            else if(code.StartsWith("TCP_CONNECTION_REFUSED",StringComparison.Ordinal))
                __0="Refused. Check the host address and room.";
            else if(code.StartsWith("TCP_CONNECT_TIMEOUT",StringComparison.Ordinal))
                __0="Host timed out. Check connectivity.";
            else if(code.StartsWith("LOAD_TIMEOUT",StringComparison.Ordinal) || code.StartsWith("SAVE_LOAD_TIMEOUT",StringComparison.Ordinal))
                __0="Load timed out. Rejoin from the title screen.";
            else if(code.StartsWith("REGISTRY_BUILD_FAILED",StringComparison.Ordinal))
                __0="Scene load failed. Return to title and rejoin.";
            else if(code.StartsWith("REGISTRY_REQUEST_FAILED",StringComparison.Ordinal) || code.StartsWith("TRANSPORT_TICK_FAILED",StringComparison.Ordinal))
                __0="Disconnected. Check the host and rejoin.";
            else if(code.StartsWith("RESYNC_REQUIRED",StringComparison.Ordinal) || code.StartsWith("ENTITY_BINDING_INCOMPLETE",StringComparison.Ordinal) ||
                    code.StartsWith("BINDING_COUNT_MISMATCH",StringComparison.Ordinal) || code.StartsWith("BINDING_SCENE_MISMATCH",StringComparison.Ordinal))
                __0="World mismatch. Check mods and rejoin.";
        }
        static void ButtonRow(CoopMenu menu, string key, string label, float y, Action click, float size = 22) =>
            menu.Option(key, label, y, click, size);
        static void StartingServer(){earlyHost=room!=null && room.Host && room.Phase==Stage.Lounge;}
        static void ServerStarted(){earlyHost=false;if(room!=null)room.Dirty=true;}
        // Lock a fresh co-op slot and wait for the host before entering the scene.
        internal static void CreateLobby(CoopMenu menu)
        {
            if (room != null || !menu.Valid()) return;
            if (CoopSaves.HasWorld(menu.slot)) { menu.Draw(); return; }
            var lobby = new Lobby { Host = true, Capacity = menu.capacity, Name = menu.roomName, Since = Now };
            lobby.Target = lobby.Capacity;
            lobby.Party[0] = new Member { Name = Game.ConfiguredPlayerName, Ready = true, Requested = true };
            room = lobby;
            postponing = true;
            try
            {
                if (!CoopSaves.TryHost(menu.slot, out var error) || !lobby.Held)
                {
                    lobby.Abandoned = true;
                    room = null;
                    menu.message = error;
                    menu.Draw();
                    return;
                }
            }
            finally { postponing = false; }
            Core.currentProfile.skippedPrologue = false;
            Singleton<Controller>.Instance.skipTutorial = false;
            menu.Open(CoopMenu.Page.Busy);
            BeginServer(menu);
        }
        static void InviteFriends()
        {
            if(room==null || !room.Host || room.Phase!=Stage.Lounge || !Hosting || !CoopRooms.IsSteam)return;
            if(room.Party.Count>=room.Capacity){Tip("Room full");return;}
            string status=CoopRooms.Status;
            CoopRooms.Invite();
            if(!string.IsNullOrEmpty(CoopRooms.Status) && CoopRooms.Status!=status)Tip(CoopRooms.Status,7);
        }
        static void BeginServer(CoopMenu menu)
        {
            if(room==null || !room.Host || room.Phase!=Stage.Lounge)return;
            CoopRooms.Host(menu.steam,room.Name,room.Capacity,17777);
            room.Dirty=true;
            Log.LogInfo($"[Together] Prologue room open. Waiting for {room.Capacity} players.");
        }
        static void DeferNew(ref IEnumerator __result)
        {
            if(postponing && room!=null && room.Host)
            {
                room.Held=true; __result=Park(room,__result);return;
            }
            // initLoadGame calls initNewGame too. Retain the original prologue choice on load
            // so a temporary flag used to prevent duplicate generation stays out of the save.
            var profile=Core.currentProfile;
            if(profile!=null && profile.Active && CoopSaves.IsHost)
                __result=RestoreChoice(__result,profile,profile.skippedPrologue);
        }
        static IEnumerator RestoreChoice(IEnumerator load,GameProfile profile,bool skipped)
        {
            try
            {
                while(load.MoveNext())
                {
                    profile.skippedPrologue=skipped;
                    yield return load.Current;
                }
            }
            finally { profile.skippedPrologue=skipped;(load as IDisposable)?.Dispose(); }
        }
        static IEnumerator Park(Lobby l,IEnumerator original)
        {
            while(!l.Abandoned && !l.Started)yield return null;
            if(!l.Abandoned)yield return original;
        }
        static void JoinedLobby(int peer)
        {
            if(room==null || !room.Host || room.Phase>=Stage.Intro || room.Party.ContainsKey(peer))return;
            room.Party[peer]=new Member();if(room.Phase==Stage.Lounge && room.Party.Count>room.Target)room.Target=room.Party.Count;
            room.Dirty=true;
        }
        static void LeftLobby(int peer)
        {
            if(room==null || !room.Host)return;
            room.Deferred.Remove(peer);room.Party.Remove(peer);room.Dirty=true;
            if(room.Phase<Stage.Intro)Roster();
        }
        static void ClosedLobby()
        {
            if(earlyHost || room==null)return;
            if(room.Host && room.Phase==Stage.Lounge)
            {
                room.Party.Clear();room.Party[0]=new Member{Name=Game.ConfiguredPlayerName,Ready=true,Requested=true};
                room.Dirty=true;return;
            }
            ResetRoom();
        }
        static void ResetRoom()
        {
            if(room!=null)room.Abandoned=true;
            room=null;enterCount=0;
        }
        static bool QueueGuest(int __0)
        {
            if(room==null || !room.Host || room.Phase==Stage.Play || room.Transmitting==__0)return true;
            if(room.Phase==Stage.Intro){room.Deferred.Add(__0);return false;}
            if(!room.Party.TryGetValue(__0,out var p)){JoinedLobby(__0);p=room.Party[__0];}
            p.Requested=true;Roster();return false;
        }
        static string Friendly(string s)
        {
            string v=new string((s??"").Where(ch=>!char.IsControl(ch)).Take(14).ToArray()).Trim();
            return string.IsNullOrWhiteSpace(v)?"Guest":v;
        }
        static void Roster()
        {
            if(room==null || !room.Host)return;
            room.Dirty=true;
            Broadcast(Op.Lobby,w=>{
                w.Write(room.Name??"");w.Write(room.Capacity);w.Write(room.Target);w.Write((byte)room.Phase);w.Write(room.Party.Count);
                foreach(var kv in room.Party)
                {
                    w.Write(kv.Key);w.Write(kv.Value.Name??"");w.Write(kv.Value.Ready);w.Write(kv.Value.Arrived);
                }
            },true);
        }
        static void ReceiveRoster(BinaryReader f)
        {
            string name=Short(f);int capacity=Range(f.ReadInt32(),2,8);int target=Range(f.ReadInt32(),2,capacity);
            Stage s=(Stage)Range(f.ReadByte(),0,(int)Stage.Play);
            int count=Range(f.ReadInt32(),1,8);
            if(room==null)room=new Lobby{NeedRegistration=true,Since=Now};
            if(room.Host || s<room.Phase)return;
            if(s>room.Phase)room.Since=Now;
            room.Capacity=capacity;room.Target=target;room.Name=name;room.Phase=s;room.Party.Clear();
            for(int n=0;n<count;n++)
            {
                int id=f.ReadInt32();room.Party[id]=new Member{Name=Short(f),Ready=f.ReadBoolean(),Arrived=f.ReadBoolean(),Requested=true};
            }
            if(room.NeedRegistration)
            {
                room.NeedRegistration=false;
                Register(false);
            }
            room.Dirty=true;
        }
        static void Register(bool ready)
        {
            Send(0,Op.Register,w=>{w.Write(Friendly(Game.ConfiguredPlayerName));w.Write(ready);});
        }
        static void BeginPrologue()
        {
            if(room==null || !Hosting || !room.Host || !room.CanBegin || Connected.Count!=room.Guests)return;
            room.Phase=Stage.Preparing;room.Since=Now;
            Roster();
            Broadcast(Op.Launch,null,true);
            Singleton<Controller>.Instance.skipTutorial=false;Core.currentProfile.skippedPrologue=false;
            room.Started=true;room.Dirty=true;
            Log.LogInfo($"[Together] Starting the prologue with {room.Party.Count} players");
        }
        internal static void LeaveRoom(CoopMenu menu)
        {
            if (room == null || room.Phase != Stage.Lounge) return;
            if (room.Host)
            {
                if (CoopRooms.Active || CoopRooms.Busy) { CoopRooms.Close(); room.Dirty = true; }
                return;
            }
            CoopRooms.Close();
            ResetRoom();
            menu.Open(CoopMenu.Page.Choose);
        }
        internal static void DrawRoom(CoopMenu __instance)
        {
            if (!InLobby) return;
            var l = room;
            void Caption(string label, float y, bool hot = false, float size = 19) => __instance.Note(label, y, size, hot);
            string net=CoopRooms.IsSteam?"Steam Friends":"LAN";
            __instance.Note(l.Name, 192, 27, literal: true);
            Caption(Fix.Format($"{Translate(net)}   ·   Prologue   ·   {l.Party.Count} / {l.Capacity}"), 122, true);
            int i=0;
            foreach(var kv in l.Party)
            {
                string who = Translate(kv.Key == 0 ? "Host" : Game.LocalPeerId == kv.Key ? "You" : "Guest");
                string state = Translate(l.Phase > Stage.Lounge ? (kv.Value.Arrived ? "Loaded" : "Loading") : (kv.Value.Ready ? "Ready" : "Not ready"));
                Caption(who+"    "+(string.IsNullOrEmpty(kv.Value.Name)?Fix.Translate("Connecting"):kv.Value.Name)+"    "+state,90-i++*(l.Party.Count > 4 ? 18 : 33),false,l.Party.Count > 4 ? 15 : 19);
            }
            if(l.Phase>Stage.Lounge)
            {
                Caption("Creating and syncing the world",-100,true);
                Caption("The prologue starts when everyone has loaded",-149);
            }
            else if(l.Host)
            {
                if(CoopRooms.Active && Hosting)
                {
                    if(CoopRooms.IsSteam && l.Party.Count<l.Capacity)ButtonRow(__instance,"Invite","Invite Steam friends",-60,InviteFriends,20);
                    else if(l.Party.Count<l.Capacity)Caption("Friends can join from Join > LAN > Refresh",-60,false,17);
                    if(l.Capacity>2 && l.Party.Count<l.Capacity)
                        ButtonRow(__instance,"Expected",Fix.Format($"Wait for    {l.Target} players · Change"),-95,()=>{
                            l.Target=l.Target<=Math.Max(2,l.Party.Count)?l.Capacity:l.Target-1;Roster();
                        },17);
                    if(l.CanBegin)ButtonRow(__instance,"StartStory","All ready · Start prologue",-136,BeginPrologue,24);
                    else Caption(l.Party.Count<l.Target?"Waiting for players":"Waiting for everyone to ready up",-136,true);
                    ButtonRow(__instance,"EndRoom","Close room",-179,()=>LeaveRoom(__instance),18);
                }
                else if(CoopRooms.Busy || CoopRooms.Active)Caption("Opening room...",-99);
                else
                {
                    Caption(CoopRooms.Status.Length>0?CoopRooms.Status:"Room closed. Co-op save kept.",-63,true);
                    ButtonRow(__instance,"ReopenNet",Translate("Network") + "    " + Translate(__instance.steam ? "Steam Friends" : "LAN"),-110,__instance.Switch);
                    ButtonRow(__instance,"Reopen","Reopen room",-150,()=>BeginServer(__instance));
                    ButtonRow(__instance,"LeaveTitle","Back to title · Restart to change saves",-194,()=>{l.Abandoned=true;ResetRoom();__instance.Restore();},16);
                }
            }
            else
            {
                if(l.Party.TryGetValue(Game.LocalPeerId,out var me))
                    ButtonRow(__instance,"Ready",me.Ready?"Not ready":"Ready",-87,()=>Register(!me.Ready),24);
                Caption("The host starts once all players are ready",-131,true);
                ButtonRow(__instance,"Leave","Leave room",-182,()=>LeaveRoom(__instance),18);
            }
            l.Dirty = false;
        }
        static bool TutorialActive
        {
            get
            {
                var d=Singleton<Dreams>.Instance;
                return d && d.dreaming && d.preset && d.preset.name=="dream_tutorial_00";
            }
        }
        static bool WaitBeforeIntro(WorldGenerator __instance)
        {
            if(room==null || room.Phase!=Stage.Preparing)return true;
            room.Generator=__instance;
            Log.LogInfo($"[Together] Prologue wait, host {room.Host}, scene {Game.CurrentScene}, tutorial {TutorialActive}, first play {Player.Instance.firstPlay}, generated {__instance.finished}");
            return false;
        }
        static bool SkipStoryMovie(DreamTransition __instance)
        {
            if(room==null || room.Phase!=Stage.Play || room.Skipping || !__instance.skippable ||
                !__instance.isPlaying || __instance.isCutsceneTransition)return true;
            var d=Singleton<Dreams>.Instance;
            if(!d || !d.dreaming || !d.preset || d.currentTransition!=__instance ||
                 (d.preset.name!="dream_tutorial_00" && d.preset.name!="dream_tutorial_01"))return true;
            if(!room.Host)return false;
            Broadcast(Op.Movie,w=>w.Write(__instance.name));
            return true;
        }
        static bool MovieVisible()
        {
            var ui=Singleton<UI>.Instance;
            if(!ui || !ui.videoOverlay || !ui.videoOverlay.gameObject.activeInHierarchy)return false;
            var r=ui.videoOverlay.GetComponent<Renderer>();
            return r && r.enabled && r.material.color.a>.98f;
        }
        static void FinishMovie(Lobby l)
        {
            if(Now>l.SkipBefore){l.PendingMovie=null;return;}
            var d=Singleton<Dreams>.Instance;
            var t=d?d.currentTransition:null;
            if(!t || !t.isPlaying || t.name!=l.PendingMovie || t.isCutsceneTransition || !MovieVisible())return;
            l.PendingMovie=null;
            l.Skipping=true;
            try{t.skip();}
            finally{l.Skipping=false;}
        }
        internal static bool HideDuringMovie()
        {
            if(room==null || !Player.Instance || Core.loadingGame)return true;
            var ui=Singleton<UI>.Instance;
            return !ui || !ui.videoOverlay || !ui.videoOverlay.gameObject.activeInHierarchy;
        }
        // Restoring input immediately on guest load would precede the host's opening movie.
        static void HoldGuest()
        {
            if(room==null || room.Host || room.Phase!=Stage.Preparing || !Player.Instance)return;
            Core.forbidInputs=true;
            if(room.Generator && TutorialActive)Time.timeScale=0f;
        }
        static void EndOpening(Lobby l)
        {
            if(l!=room || !l.Generator || l.Phase!=Stage.Intro)return;
            l.Phase=Stage.Play;l.Since=Now;
            // activatePlayer exits early if input is already unlocked.
            Core.forbidInputs=true;
            l.Generator.activatePlayer();
            l.Fade=true;
            Log.LogInfo("[Together] Opening finished. Guest can move.");
        }
        static void CheckOpeningFade(Lobby l)
        {
            if(!l.Fade || l.Host || !l.Generator)return;
            if(!TutorialActive || Now-l.Since>15){l.Fade=false;return;}
            if(l.Generator.playingIntro || Now-l.Since<1.15f || Time.timeScale<=0)return;
            l.Fade=false;
            var ui=Singleton<UI>.Instance;
            // Loading guests skip the new-world fade. Clear only the opening white screen.
            if(ui && ui.blackScreenTop.activeSelf)
            {
                var c=ui.blackScreenTop.GetComponent<tk2dBaseSprite>().color;
                if(c.r>.8f && c.g>.8f && c.b>.8f && c.a>.98f)
                    ui.tweenBlackScreenTop(Color.clear,1.45f);
            }
        }
        static bool ContinueIntro(WorldGenerator __instance)
        {
            if(room==null || room.Phase<Stage.Preparing || room.Phase==Stage.Play)return true;
            if(room.Phase==Stage.Preparing)return false;
            if(!room.Host || !__instance.playingIntro || !Core.forbidInputs)return false;
            Broadcast(Op.ExitStage,null);
            room.Phase=Stage.Play;room.Since=Now;
            Log.LogInfo("[Together] Opening finished. Host can move.");
            return true;
        }
        static void ReleaseIntro()
        {
            if(room==null || room.Phase!=Stage.Preparing || !room.Generator)return;
            if(room.Host)Broadcast(Op.Release,null);
            room.Phase=Stage.Intro;room.Since=Now;
            if(!room.Host)Time.timeScale=0;
            Player.Instance.firstPlay=true;
            Singleton<Controller>.Instance.skipTutorial=false;
            Core.skipTutorial=false;
            Core.forbidInputs=true;
            room.Generator.tweenLoading();
            Log.LogInfo("[Together] Starting synchronized prologue");
        }
        static void LobbyPacket(int peer,Op op,BinaryReader f)
        {
            if(peer==0 && op==Op.Lobby){ReceiveRoster(f);return;}
            var l=room;
            if(l==null)return;
            if(peer==0 && !l.Host)
            {
                switch(op)
                {
                    case Op.Launch:
                        l.Since=Now;l.Started=true;l.Dirty=true;
                        Log.LogInfo("[Together] Received prologue start from host");break;
                    case Op.Release:ReleaseIntro();break;
                    case Op.Movie:
                        if(l.Phase==Stage.Play && Playing){l.PendingMovie=Short(f);l.SkipBefore=Now+12f;}
                        break;
                    case Op.ExitStage:
                        l.ExitRequested=true;
                        break;
                }
            }
            else if(peer>0 && l.Host && l.Party.TryGetValue(peer,out var m))
            {
                if(op==Op.Register && l.Phase<Stage.Intro)
                {
                    m.Name=Friendly(Short(f));m.Ready=f.ReadBoolean();Roster();
                }
                if(op==Op.Arrived && l.Phase==Stage.Preparing && Live(Game).Contains(peer))
                {
                    m.Arrived=true;Roster();
                    Log.LogInfo($"[Together] Peer {peer} loaded the prologue");
                }
            }
        }
        static string LobbyStatus
        {
            get
            {
                var l=room;
                if(l==null)return "";
                if(l.Phase==Stage.Intro)return l.Host?"Prologue · Host can skip the intro":"Prologue · Following the host";
                if(l.Phase!=Stage.Preparing)return "";
                return Translate(l.Host ? "Preparing prologue" : "Syncing prologue")+"    "+l.Party.Values.Count(x=>x.Arrived)+" / "+l.Party.Count+
                    (Visiting && !string.IsNullOrEmpty(Game.TransferProgress)?"    "+Game.TransferProgress:"");
            }
        }
        static void Transmit(Lobby l,int peer)
        {
            l.Transmitting=peer;
            try {Invoke(Game,"PrepareSave",peer);}
            catch(Exception ex)
            {
                Warning("Sending the prologue save",ex);
                Invoke(Game,"AbortJoin",peer,"Prologue transfer failed. Rejoin.");
            }
            finally {l.Transmitting=0;}
        }
        static void LobbyFrame()
        {
            var l=room;
            if(l==null)return;
            if(l.Phase==Stage.Play)
            {
                if(l.Fade)CheckOpeningFade(l);
                if(l.PendingMovie!=null)FinishMovie(l);
                if(l.Host && l.Deferred.Count>0 && Now-l.Since>2f && Playing)
                {
                    int id=l.Deferred.First();l.Deferred.Remove(id);
                    if(Connected.Contains(id))Transmit(l,id);
                }
                return;
            }
            if(!l.Host && l.Generator && (l.Phase==Stage.Preparing || l.Phase==Stage.Intro) && TutorialActive)
            {
                Core.forbidInputs=true;
                if(Time.timeScale!=0)Time.timeScale=0;
            }
            if(Now<nextLobbyUpdate)return;
            nextLobbyUpdate=Now+.1f;
            if(!l.Host && !CoopRooms.Active && !CoopRooms.Busy && !Core.loadingGame)
            {
                ResetRoom();
                if (Menu && Game.CurrentScene == "Darkwood" && Menu.page == CoopMenu.Page.Busy) Menu.Draw();
                return;
            }
            if (l.Dirty && Game.CurrentScene == "Darkwood" && Menu && Menu.page == CoopMenu.Page.Busy) Menu.Draw();
            if(l.Phase==Stage.Intro && l.Generator && l.Generator.playingIntro)
            {
                if(!l.Host && l.ExitRequested && (Now-l.Since>18f || MovieVisible()))EndOpening(l);
                else if(l.Host && Now-l.Since>150f)l.Generator.activatePlayer();
                return;
            }
            if(l.Phase!=Stage.Preparing || !l.Generator || !l.Generator.finished || !Player.Instance || Core.loadingGame)return;
            if(!TutorialActive)
            {
                if(++enterCount%150==5)Log.LogWarning($"[Together] Waiting for prologue in {Singleton<OutsideLocations>.Instance.currentLocationName}");
                return;
            }
            if(!l.Host)
            {
                if(!l.SentArrival && Visiting && Game.State==ConnectionState.Ready)
                {
                    l.SentArrival=Send(0,Op.Arrived);
                    Log.LogInfo("[Together] Guest in dream, waiting for the group");
                }
                return;
            }
            if(!Hosting || !(bool)Read(Game,"hostRegistryStable") || (bool)Read(Game,"registryDirty"))return;
            if(!l.Open)
            {
                var manager=Singleton<SaveManager>.Instance;
                if(!manager || manager.dontSave || !CoopSaves.IsHostProfile(manager))return;
                if(!Core.currentProfile.Active)manager.saveGameProfiles();
                l.Open=true;l.Party[0].Arrived=true;Roster();
                Log.LogInfo("[Together] World and prologue ready. Sending the save.");
            }
            foreach(var kv in l.Party.ToArray())
            {
                if(kv.Key==0 || !kv.Value.Requested || kv.Value.Loaded || !Connected.Contains(kv.Key))continue;
                kv.Value.Loaded=true;
                Transmit(l,kv.Key);
                return;
            }
            if(l.Party.Values.All(p=>p.Arrived))ReleaseIntro();
        }
    }
}
