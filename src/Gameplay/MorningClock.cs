// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System.IO;
using BepInEx.Configuration;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether;

internal enum MorningRule { HostLeaves, AnyoneLeaves, OnWaking }

internal static partial class Fix
{
    enum DawnState : byte { Closed, Frozen, Running }
    static ConfigEntry<MorningRule> morningPolicy;
    internal static MorningRule MorningChoice => morningPolicy.Value;
    internal static void SelectMorning(MorningRule rule) => morningPolicy.Value=rule;
    static int lastDawnDay=-1, movingDay=-1, remoteDay=-1, remoteMinute;
    static DawnState lastDawnState,remoteDawn;
    static float nextDawnStatus;
    internal static void InstallMorningClock(ConfigFile config)
    {
        morningPolicy=config.Bind("Hosting","MorningClock",MorningRule.HostLeaves,
            "Resume the morning clock when the host leaves, when anyone leaves, or on waking.");
        Hook(typeof(Location),"OnTriggerExit",nameof(BeforeDawnExit),args:new[]{typeof(Collider)});
    }
    static void ClearMorningClock()
    {
        lastDawnDay=movingDay=remoteDay=-1;
        lastDawnState=remoteDawn=DawnState.Closed;
        remoteMinute=0;nextDawnStatus=0;
    }
    static bool InDawnWorld()
    {
        if(!Underway || InLobby || Core.EnteringDream || !Player.Instance.whereAmI)return false;
        var dreams=Singleton<Dreams>.Instance;
        return !dreams || !dreams.dreaming;
    }
    // Only the original hideout trigger counts as leaving. Joining a room,
    // interpolation, a missing connection or closing a menu must not start the clock.
    static bool BeforeDawnExit(Location __instance,Collider __0)
    {
        if(!Visiting || !__instance || __instance.isSubLocation || !__instance.playerBase ||
           !__0 || !InDawnWorld() || __0.GetComponent<Player>()!=Player.Instance)return true;
        var clock=Singleton<Controller>.Instance;
        if(!clock || (!clock.isAfterNight && clock.CurrentTime!=(int)clock.dayTime+1) ||
           Location.getAtPos(Player.Instance.transform.position,false)==__instance)return true;
        ReportEntrance();
        Send(0,Op.HideoutExit,w=>{w.Write(clock.day);w.Write(__instance.chapterId);w.Write(__instance.hideoutId);});
        return false;
    }
    static void MorningPacket(int peer,Op op,BinaryReader r)
    {
        if(op==Op.MorningStatus)
        {
            if(peer!=0 || !Visiting)return;
            int day=r.ReadInt32(),minute=r.ReadInt32();
            byte state=r.ReadByte();
            if(day<0 || minute<0 || minute>=1440 || state>(byte)DawnState.Running)return;
            remoteDay=day;remoteMinute=minute;remoteDawn=(DawnState)state;
            return;
        }
        if(peer<=0 || !Hosting || !InDawnWorld() || MorningChoice!=MorningRule.AnyoneLeaves ||
           !HasReport(peer,AreaKey(),false))return;
        var c=Singleton<Controller>.Instance;
        var home=Player.Instance.whereAmI.bigLocation;
        if(!c || !c.isAfterNight || c.CurrentTime!=(int)c.dayTime+1 || c.day!=r.ReadInt32() ||
           movingDay==c.day || !home || !home.playerBase || home.chapterId!=r.ReadInt32() ||
           home.hideoutId!=r.ReadInt32() || Location.getAtPos(present[peer].Feet,false)==home)return;
        LeaveDawn(c,home);
    }
    static void LeaveDawn(Controller c,Location home)
    {
        var dialog=Singleton<UI>.Instance?.dialogueWindow;
        if(home && home.trader && dialog && dialog.npc && dialog.npc.gameObject==home.trader)
            InterruptMarket(Player.Instance,home);
        if(c.CurrentTime==(int)c.dayTime+1){c.endAfterNight(false);return;}
        // Clock replication may already have advanced past the next minute.
        // Replaying endAfterNight here would tick again, possibly into the night.
        c.isAfterNight=false;c.gaveAfterNightRewards=false;
        c.removeAfterNightEffect();
        if(home && home.trader)home.despawnTrader();
    }
    static void TickMorning()
    {
        if(!InDawnWorld())return;
        var c=Singleton<Controller>.Instance;
        if(!c)return;
        int first=(int)c.dayTime+1;
        if(Visiting)
        {
            if(!c.isAfterNight || remoteDay!=c.day || remoteMinute<first)return;
            if(remoteDawn==DawnState.Closed && remoteMinute>first)
                LeaveDawn(c,Player.Instance.whereAmI.bigLocation);
            else if(remoteDawn==DawnState.Running && Player.Instance.effects.hasEffectType(CharacterEffectType.timeFreeze))
                c.removeAfterNightEffect();
            return;
        }
        if(!Hosting)return;
        if(c.isAfterNight && c.CurrentTime==first && MorningChoice==MorningRule.OnWaking)
            movingDay=c.day;
        if(c.isAfterNight && movingDay==c.day)
        {
            // Keep the trader, reputation and normal dawn script. Only remove
            // the clock effect. The manual multiplayer pause is independent.
            if(Player.Instance.effects.hasEffectType(CharacterEffectType.timeFreeze))c.removeAfterNightEffect();
            if(c.CurrentTime>=(int)c.nightTime)LeaveDawn(c,Player.Instance.whereAmI.bigLocation);
        }
        var state=!c.isAfterNight ? DawnState.Closed : movingDay==c.day ? DawnState.Running : DawnState.Frozen;
        bool changed=lastDawnDay!=c.day || lastDawnState!=state;
        if(!changed && Now<nextDawnStatus)return;
        if(changed)Game.BroadcastClockState();
        lastDawnDay=c.day;lastDawnState=state;nextDawnStatus=Now+5;
        Broadcast(Op.MorningStatus,w=>{w.Write(c.day);w.Write(c.CurrentTime);w.Write((byte)state);});
    }
}
