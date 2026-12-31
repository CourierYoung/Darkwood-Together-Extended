// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // Both a fresh location report and the live replicated position must agree.
        // Old reports cannot stand in for someone still loading or walking away.
        const float GatherRadius=235f;
        sealed class Attendance
        {
            internal string Area;
            internal bool Busy;
            internal float Seen;
            internal Vector3 Feet;
        }
        static readonly Dictionary<int,Attendance> present=new Dictionary<int,Attendance>();
        static float nextPresence, nextNotice, nextEventCheck;
        static string lastArea="";
        static bool lastBusy;
        static int entranceRound;
        static Vector3 entranceAt;
        static string entranceArea;
        sealed class PendingExit
        {
            internal int Peer;
            internal string Area, Name;
            internal Vector3 At;
            internal float Until;
        }
        static PendingExit requestedExit;
        static GameEvents heldScene;
        static Vector3 sceneAt;
        static string sceneArea;
        static bool releasingScene;
        static string AreaKey()
        {
            var d=Singleton<Dreams>.Instance;
            var o=Singleton<OutsideLocations>.Instance;
            string place=d && d.dreaming && d.preset ? "d/"+d.preset.name : o && o.playerInOutsideLocation ? o.currentLocationName : "";
            return Game.CurrentScene+"/"+place;
        }
        static bool OccupiedHands()
        {
            var p=Player.Instance;
            return !p || LiveEscape.CapturesInput || p.inLevelingMenu || p.endingSleep || p.inMenu() || p.inDialogue || p.openedItemInventory ||
                p.Inventory && p.Inventory.open || choosingTrait || Core.Paused ||
                Singleton<Controller>.Instance?.playingCutscene==true || Singleton<OutsideLocations>.Instance?.loading==true;
        }
        static void ClearGathering()
        {
            present.Clear(); nextPresence=nextNotice=nextEventCheck=0;lastArea="";
            entranceRound=0;heldScene=null;requestedExit=null;releasingScene=false;
            DismissGatherNotice();
            ClearJointDream();
        }
        // Send on the same reliable connection immediately before requesting entry.
        // Interpolated avatar coordinates can still refer to the previous room.
        internal static void ReportEntrance()
        {
            if(!Visiting || !Playing)return;
            SendPresence(AreaKey(),OccupiedHands());
        }
        static void SendPresence(string area,bool busy)
        {
            lastArea=area;lastBusy=busy;nextPresence=Now+.32f;
            Send(0,Op.Presence,w=>{w.Write(area);w.Write(busy);WritePos(w,Player.Instance.transform.position);});
        }
        static void GatheringFrame()
        {
            if(!Playing){ResetCheckpoint();return;}
            if(Visiting)
            {
                string area=AreaKey();
                bool busy=OccupiedHands();
                if(area!=lastArea || busy!=lastBusy || Now>=nextPresence)
                    SendPresence(area,busy);
            }
            if(!Hosting)return;
            if(requestedExit!=null)CheckExitRequest();
            if(heldScene && Now>=nextEventCheck)
            {
                nextEventCheck=Now+.18f;
                var g=heldScene;
                if(!g || g.fired && !g.multipleFire || sceneArea!=AreaKey() || !g.gameObject.activeInHierarchy){heldScene=null;EndCheckpoint(Meeting.Scene);}
                else if(!Core.Paused && ConfirmAt(Meeting.Scene,sceneAt,g.GetInstanceID()))
                {
                    heldScene=null;releasingScene=true;
                    try
                    {
                        EndCheckpoint(Meeting.Scene);
                        if(IsBed(g))Singleton<Events>.Instance.fireWorldEvent(SleepChoice);
                        else g.fire();
                    }
                    finally{releasingScene=false;}
                }
            }
            TryJointDream();
        }
        static void GatheringPacket(int peer,Op op,BinaryReader f)
        {
            if(op==Op.GatherNotice && Visiting && peer==0)
            {
                int count=Range(f.ReadInt32(),0,256),total=Range(f.ReadInt32(),1,256);
                ShowGatherNotice(count,total,f.ReadBoolean());
                return;
            }
            if(!Hosting || peer<=0)return;
            if(op==Op.Presence)
            {
                present[peer]=new Attendance {Area=Short(f,160),Busy=f.ReadBoolean(),Feet=ReadPos(f),Seen=Now};
                return;
            }
            if(op!=Op.SceneRequest || heldScene)return;
            var request=new PendingExit { Peer=peer,Name=Short(f,160),Area=Short(f,160),At=ReadPos(f),Until=Now+3f };
            if(!Playing || request.Area!=AreaKey() || !Connected.Contains(peer))return;
            // A one-shot area can fire before the host receives the last movement.
            // Keep only the most recent request. Recheck the live positions below.
            requestedExit=request;
            CheckExitRequest();
        }
        static void CheckExitRequest()
        {
            var request=requestedExit;
            int peer=request.Peer;
            string area=request.Area,name=request.Name;
            var pos=request.At;
            if(heldScene || Now>=request.Until || area!=AreaKey() || !Connected.Contains(peer) || Game.Combat.IsDown(peer))
            {
                requestedExit=null;
                return;
            }
            if(!HasReport(peer,area,false) || Dist2(present[peer].Feet,pos)>340*340 || !Nearby(peer,pos,340f))return;
            requestedExit=null;
            // Do not run arbitrary GameEvents named in a request. Only an active,
            // nearby chapter exit in this very map is eligible, with intact conditions.
            var g=UnityEngine.Object.FindObjectsOfType<GameEvents>()
                .FirstOrDefault(e=>e && e.name==name && !e.fired && IsSceneExit(e) && Dist2(ExitPoint(e),pos)<18*18);
            if(!g || !g.isActiveAndEnabled)return;
            var triggers=g.GetComponent<EventTriggers>();
            if(triggers && (!triggers.isActiveAndEnabled || triggers.eventTriggers.Any(t=>t.gameEvents==g) &&
               !triggers.eventTriggers.Any(t=>t.gameEvents==g && !t.disabled && t.requirementsMet())))return;
            var target=ExitPoint(g);
            if(!Nearby(peer,target,360f))return;
            HoldScene(g,target);
        }
        static bool HasReport(int id,string area,bool idle) =>
            present.TryGetValue(id,out var a) && Now-a.Seen<=1.8f && a.Area==area && (!idle || !a.Busy);
        static int shownHere=-1,shownTotal;
        static bool shownOven;
        static string gatherTip="";
        static void ShowGatherNotice(int count,int total,bool oven)
        {
            string message=count==total ?
                Fix.Translate("Everyone is here. Finish actions and close menus.") : oven ?
                Fix.Translate("Dream ready. Gather at the oven.") :
                Fix.Translate("Gather at the entrance to continue.");
            var next=$"{message}  {count}/{total}";
            if(next==gatherTip && tip==gatherTip)tipEnd=Now+3.9f;
            else Tip(next,3.9f);
            gatherTip=next;
        }
        internal static void DismissGatherNotice()
        {
            if(tip==gatherTip)tipEnd=0;
            gatherTip="";shownHere=-1;nextNotice=0;
        }
        static bool AllHere(Vector3 point,bool idle,bool oven=false,bool notify=true)
        {
            if(!Hosting || Connected.Count==0)return true;
            if(!Playing || !Live(Game).SetEquals(Connected))return false;
            string area=AreaKey();
            int total=1+Math.Max(Connected.Count,Host(Game).ReadyPeerCount);
            int count=!Game.Combat.IsDown(0) && Dist2(Player.Instance.transform.position,point)<=GatherRadius*GatherRadius ? 1 : 0;
            bool busy=idle && OccupiedHands();
            var active=Live(Game);
            foreach(var id in Connected)
            {
                if(!active.Contains(id) || !Game.Players.IsInventoryBootstrapReady(id) || Game.Combat.IsDown(id) ||
                   !HasReport(id,area,false) || Dist2(present[id].Feet,point)>GatherRadius*GatherRadius ||
                   !Game.Players.RemotePlayers.TryGetPosition(id,out var pos) || Dist2(pos,point)>GatherRadius*GatherRadius)continue;
                count++;
                if(idle && present[id].Busy)busy=true;
            }
            if(count==total && !busy)
            {
                if(shownHere>=0)DismissGatherNotice();
                return true;
            }
            if(notify && (Now>=nextNotice || ((count!=shownHere || total!=shownTotal || oven!=shownOven) && Now>=nextNotice-3.3f)))
            {
                nextNotice=Now+3.6f;
                shownHere=count;shownTotal=total;shownOven=oven;
                ShowGatherNotice(count,total,oven);
                Broadcast(Op.GatherNotice,w=>{w.Write(count);w.Write(total);w.Write(oven);});
            }
            return false;
        }
        internal static bool TrackEntrance(int peer,int round)
        {
            if(entranceRound==round)return true;
            if(!Playing)return false;
            string area=AreaKey();
            if(peer>0 && !HasReport(peer,area,false))return false;
            entranceRound=round;entranceArea=area;
            entranceAt=peer==0 ? Player.Instance.transform.position : present[peer].Feet;
            return true;
        }
        internal static bool EntranceReady(int round) => entranceRound==round && entranceArea==AreaKey() && ConfirmAt(Meeting.Entrance,entranceAt,round);
        internal static void ForgetEntrance(){entranceRound=0;EndCheckpoint(Meeting.Entrance);}
        const string Corridor="epilog_part1b_corridor_dream", SleepChoice="player_lieDown";
        static bool IsBed(GameEvents g) => g && g.name=="player_lieDown_epilogue" && FinalArea==Apartment;
        static Vector3 ExitPoint(GameEvents g)
        {
            if(IsBed(g))
            {
                var bed=Singleton<Dreams>.Instance.dreamLocation.GetComponentsInChildren<NPC>()
                    .FirstOrDefault(n=>n && n.name=="bed_npc");
                if(bed)return bed.transform.position;
            }
            return g.transform.position;
        }
        // The apartment's conversation fires a world event rather than an area.
        // Defer the outer event, including its broadcast, until the group is at the bed.
        internal static bool AllowStoryEvent(Events events,string name)
        {
            if(name!=SleepChoice || !Playing || Game.ApplyingAuthoritativeInventory ||
               FinalArea!=Apartment || !events.worldEvents.TryGetValue(name,out var g) || !IsBed(g))return true;
            if(g.fired && !g.multipleFire)return false;
            return SceneAllowed(g);
        }
        static bool IsSceneExit(GameEvents g)
        {
            if(!g || g.events==null)return false;
            if(IsBed(g) || FinalArea==Apartment && g.name==HoleName+"_enter")return true;
            foreach(var e in g.events)
            {
                if(e.type==GameEvent.Type.transportPlayerToObject && e.activeModifier && e.intValue==2 && Game.CurrentScene=="chapter1")return true;
                if(e.type==GameEvent.Type.endDream && (SecondPart || FinalArea==Apartment || FinalArea==Town || FinalArea==Corridor))return true;
            }
            return false;
        }
        static void HoldScene(GameEvents g,Vector3 at)
        {
            if(heldScene)return;
            requestedExit=null;heldScene=g;sceneAt=at;sceneArea=AreaKey();nextEventCheck=0;
        }
        static bool SceneAllowed(GameEvents g)
        {
            if(releasingScene || !Playing || !g || g.fired && !g.multipleFire || !IsSceneExit(g))return true;
            var pos=ExitPoint(g);
            if(Visiting && !(bool)Read(Game,"applyingDreamExit"))
            {
                ReportEntrance();
                Send(0,Op.SceneRequest,w=>{w.Write(g.name);w.Write(AreaKey());WritePos(w,pos);});
                return false;
            }
            if(!Hosting || Connected.Count==0)return true;
            var feet=Player.Instance.transform.position;
            if(Dist2(pos,feet)>330*330)pos=feet; // scripted events can be owned by a distant manager
            HoldScene(g,pos);
            return false;
        }
    }
}
