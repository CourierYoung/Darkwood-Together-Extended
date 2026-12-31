#nullable disable
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        const string Apartment="epilog_part1c_room_dream", Pit="epilog_part2_crater";
        const string HoleName="HOLE_room_epilog_01";
        static readonly string[] roomObjects=Enumerable.Range(1,18)
            .SelectMany(n=>new[]{"floor_epilog_"+n.ToString("00"),"floor_epilog_"+n.ToString("00")+"_sensor_event"})
            .Concat(new[]{HoleName,HoleName+"_enter_msg",HoleName+"_enter","Bed_npc","Bed_epilog_01"}).ToArray();
        static readonly GameObject[] furniture=new GameObject[roomObjects.Length];
        static readonly Dictionary<int,int> lastCut=new Dictionary<int,int>();
        static Location stagedEnding;
        static float updateEnding,nextVisual;
        static ulong lastVisual;
        static int cutNumber;
        static string FinalArea
        {
            get
            {
                if(!Player.Instance || !Player.Instance.inEpilogue)return "";
                var d=Singleton<Dreams>.Instance;
                return d && d.dreaming && !d.switchingDream && d.preset && d.dreamLocation
                    && d.dreamLocation.gameObject.activeInHierarchy?d.preset.name:"";
            }
        }
        static void InstallFinale()
        {
            Hook(typeof(Item),"disarm",nameof(AskForBoard));
            Hook(typeof(Dreams),"initiateEndDreaming",nameof(GuestAppearance));
            InstallCrater();
        }
        static void ClearFinale()
        {
            stagedEnding=null;updateEnding=nextVisual=0;lastVisual=0;cutNumber=0;
            Array.Clear(furniture,0,furniture.Length);lastCut.Clear();
            ResetCrater();
        }
        static void FinalFrame()
        {
            if(Now<updateEnding)return;
            updateEnding=Now+.12f;
            if(!Underway || outcomePlaying || !Player.Instance.inEpilogue)
            {
                if(!ReferenceEquals(stagedEnding,null))ClearFinale();
                return;
            }
            var area=FinalArea;
            if(area!=Apartment && area!=Pit)return;
            var loc=Singleton<Dreams>.Instance.dreamLocation;
            if(stagedEnding!=loc)
            {
                ClearFinale();stagedEnding=loc;
                if(area==Pit)PrepareCrater(loc);
                else
                {
                    foreach(var t in loc.GetComponentsInChildren<Transform>(true))
                    {
                        int i=Array.IndexOf(roomObjects,t.name);
                        if(i>=0)furniture[i]=t.gameObject;
                    }
                }
            }
            if(area==Pit){CraterFrame();return;}
            if(!Hosting || Live(Game).Count==0)return;
            ulong shown=0;
            for(int i=0;i<furniture.Length;i++)
                if(furniture[i] && furniture[i].activeSelf)shown|=1UL<<i;
            if(shown==lastVisual && Now<nextVisual)return;
            nextVisual=Now+1.5f;lastVisual=shown;
            Broadcast(Op.RoomView,w=>w.Write(shown));
        }
        // Floor panels use trap disarming. Story flags alone leave the boards and hole unchanged.
        // The guest identifies a panel. The host checks position and state before disarming it.
        static bool AskForBoard(Item __instance)
        {
            if(!Visiting || !__instance || FinalArea!=Apartment || !__instance.doesNotNeedItemToDisarm)return true;
            int i=Array.IndexOf(roomObjects,__instance.gameObject.name);
            if(i<0 || i>=36 || (i&1)==0)return true;
            if(furniture[i]==__instance.gameObject && __instance.gameObject.activeInHierarchy)
                Send(0,Op.LiftBoard,w=>w.Write((byte)i));
            return false;
        }
        static void ApplyRoom(int peer,Op op,BinaryReader f)
        {
            if(FinalArea!=Apartment || stagedEnding!=Singleton<Dreams>.Instance.dreamLocation)return;
            if(op==Op.RoomView && peer==0 && Visiting)
            {
                ulong bits=f.ReadUInt64();
                for(int i=0;i<furniture.Length;i++)
                {
                    var go=furniture[i];if(!go)continue;
                    bool visible=(bits&(1UL<<i))!=0;
                    if(go.activeSelf!=visible)go.SetActive(visible);
                }
            }
            else if(op==Op.LiftBoard && Hosting && peer>0)
            {
                int i=f.ReadByte();
                if(i>=36 || (i&1)==0)return;
                var go=furniture[i];
                if(!go || !go.activeInHierarchy || !Nearby(peer,go.transform.position,350))return;
                var trigger=go.GetComponent<Trigger>();var item=go.GetComponent<Item>();
                if(trigger && trigger.canDisarm && item && item.doesNotNeedItemToDisarm)item.disarm();
            }
        }

        // The hole changes clothes and animations locally while the framework relays dream endings.
        // Apply a target state so repeated messages are harmless.
        static void GuestAppearance(Dreams __instance)
        {
            if(Visiting && __instance.outcome=="hole" && FinalArea==Apartment &&
                (bool)Read(Game,"applyingDreamExit") && !Player.Instance.naked)
                Player.Instance.special_removeClothes();
        }
        static void FinalePacket(int peer,Op op,BinaryReader f)
        {
            if(op==Op.RoomView || op==Op.LiftBoard)ApplyRoom(peer,op,f);
            else if(op==Op.PitView || op==Op.PitHit)CraterPacket(peer,op,f);
        }
    }
}
