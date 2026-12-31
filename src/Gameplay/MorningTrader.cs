// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;

namespace DarkwoodTogether;

internal static partial class Fix
{
    // The player script only plays the transition and schedules lieDown. The
    // vanilla Character.die2 also removes the visitor and ends the entire dawn.
    // Keep those two decisions separate. Only the host records real hits.
    static readonly HashSet<string> morningAttackers=new(StringComparer.Ordinal);
    static int morningDay=-1, morningEvent, receivedMorningEvent;
    static bool morningFinished;
    static string refusalFile;
    static int refusedDay=-1;
    static Player knockedByTrader;
    static float lieDownDue;

    static void InstallMorningTrader()
    {
        Hook(typeof(Character),"getHit",nameof(BeforeMorningHit),args:new[]{
            typeof(float),typeof(Transform),typeof(bool),typeof(bool),typeof(bool),
            typeof(bool),typeof(bool),typeof(bool),typeof(bool)});
        Hook(typeof(Player),"onEndSleep",after:nameof(EndTraderKnockout));
    }

    static void ForgetMorning()
    {
        temporaryTraderIds.Clear();
        morningAttackers.Clear();
        morningDay=-1;
        refusalFile=null;refusedDay=-1;
        morningFinished=false;
        morningEvent=receivedMorningEvent=0;
        knockedByTrader=null;
        lieDownDue=0;
    }

    // Location.wolf is a completely different visitor, even at the same hideout.
    internal static Character CurrentVisitor()
    {
        if(!Underway)return null;
        var clock=Singleton<Controller>.Instance;
        var home=Player.Instance.whereAmI?.bigLocation;
        if(!clock || !clock.isAfterNight || !home || !home.playerBase || !home.trader)return null;
        return home.trader.GetComponent<Character>();
    }

    static Character ShotVisitor(RaycastHit hit)
    {
        if(!hit.collider)return null;
        var ch=hit.collider.GetComponentInParent<Character>();
        return TraderHome(ch) && !ch.isUnderwater && !ch.isUnderground && !ch.ethereal ? ch : null;
    }

    static Location TraderHome(Character target)
    {
        if(!target || !(target.isNightTrader || target.npc && target.npc.trader))return null;
        var home=Player.Instance.whereAmI?.bigLocation;
        if(!home || home.trader!=target.gameObject)home=target.GetComponentInParent<Location>();
        return home && home.playerBase && home.trader==target.gameObject ? home : null;
    }

    static readonly Dictionary<int,string> temporaryTraderIds=new();
    static void ClearTemporaryTraderId(int peer)
    {
        if(temporaryTraderIds.TryGetValue(peer,out var temp))morningAttackers.Remove(temp);
        temporaryTraderIds.Remove(peer);
    }

    // Persist per co-op world and calendar day. Never key a refusal to a nickname,
    // the visitor's Unity instance or an IP address.
    static string TraderAccount(int peer)
    {
        if(peer==0)return SupplyBook.Account("host");
        if(!Game.Players.TryGetGuestKey(peer,out string key) || string.IsNullOrEmpty(key))
        {
            // A connection number may be reused by somebody else after a leave.
            if(!temporaryTraderIds.TryGetValue(peer,out var temp))
                temporaryTraderIds[peer]=temp=Guid.NewGuid().ToString("N");
            return temp;
        }
        string id=SupplyBook.Account("guest/"+key);
        if(temporaryTraderIds.TryGetValue(peer,out var provisional))
        {
            temporaryTraderIds.Remove(peer);
            if(morningAttackers.Remove(provisional)){morningAttackers.Add(id);SaveRefusals();}
        }
        return id;
    }
    static void LoadRefusals(int day)
    {
        if(!Hosting || !CoopSaves.IsHost || string.IsNullOrEmpty(CoopSaves.WorldId))return;
        string path=Path.Combine(CoopSavePaths.Root,"Characters",SupplyBook.Account(CoopSaves.WorldId),"morning.visits");
        if(path==refusalFile && morningDay==day)return;
        bool sameDay=morningDay==day && refusalFile==null;
        if(!sameDay)morningAttackers.Clear();
        morningFinished=false;morningDay=day;refusalFile=path;
        try
        {
            CoopSavePaths.Validate(path);
            if(!File.Exists(path))return;
            using var r=new BinaryReader(File.OpenRead(path));
            if(r.BaseStream.Length>65536 || r.ReadInt32()!=day)return;
            int count=Range(r.ReadInt32(),0,512);
            var saved=new HashSet<string>(StringComparer.Ordinal);
            for(int i=0;i<count;i++)saved.Add(Short(r,128));
            morningAttackers.UnionWith(saved);
        }
        catch(Exception e){Warning("Reading morning trader visits",e);}
    }
    static void SaveRefusals()
    {
        if(refusalFile==null)return;
        try
        {
            var staged=refusalFile+".new";
            CoopSavePaths.Validate(staged);
            Directory.CreateDirectory(Path.GetDirectoryName(refusalFile));
            using(var w=new BinaryWriter(File.Create(staged)))
            {
                var saved=new HashSet<string>(morningAttackers);
                saved.ExceptWith(temporaryTraderIds.Values);
                w.Write(morningDay);w.Write(saved.Count);
                foreach(var id in saved)w.Write(id);
            }
            CoopSavePaths.Commit(staged,refusalFile);
        }
        catch(Exception e){Warning("Saving morning trader visits",e);}
    }
    static int RefusalFor(int id)
    {
        var c=Singleton<Controller>.Instance;
        if(!c)return -1;
        LoadRefusals(c.day);
        return morningDay==c.day && morningAttackers.Contains(TraderAccount(id))?c.day:-1;
    }
    static bool RefusedAtCounter(DialogueWindow shop)
    {
        if(!Underway || !shop || !shop.npc || !TraderHome(shop.npc.GetComponent<Character>()))return false;
        var clock=Singleton<Controller>.Instance;
        if(!clock || (Hosting?RefusalFor(0):refusedDay)!=clock.day)return false;
        Tip("The trader refuses to trade with you today.");
        return true;
    }

    static bool BeforeMorningHit(Character __instance,float __0,Transform __1)
    {
        if(!Underway || (Hosting && Game.ReadyPeerCount==0))return true;
        var home=TraderHome(__instance);
        if(!home)return true;
        // Client shots and mirrored throws must never kill the client's local copy.
        if(!Hosting)return false;
        var clock=Singleton<Controller>.Instance;
        if(!clock || !clock.isAfterNight || !__instance.alive || __instance.dying ||
           !__instance.initialized || __instance.invulnerable || !(__0>0f) || !Finite(__0) || !__1)return false;
        int attacker=0;
        if(__1!=Player.Instance.transform &&
           (!Game.Combat.TryAttackOwner(__1,out attacker) || !Live(Game).Contains(attacker)))return false;

        LoadRefusals(clock.day);
        if(morningDay!=clock.day)
        {
            morningDay=clock.day;
            morningAttackers.Clear();
            morningFinished=false;
        }
        if(morningFinished)return false;
        if(morningAttackers.Add(TraderAccount(attacker)))SaveRefusals();
        // Compare identities against the CURRENT ready roster, including the host.
        // A leave is never an attack. Old members cannot count for new arrivals.
        bool all=morningAttackers.Contains(TraderAccount(0));
        foreach(int peer in Live(Game))
            if(!morningAttackers.Contains(TraderAccount(peer))){all=false;break;}
        morningFinished=all;
        int serial=++morningEvent;
        int day=clock.day,chapter=home.chapterId,hideout=home.hideoutId;
        void WriteEvent(BinaryWriter w)
        {
            w.Write(serial);w.Write(day);w.Write(chapter);w.Write(hideout);w.Write(all);
        }
        // A personal knockout never sends an event to bystanders (including a
        // host with an open exchange). Send the final event BEFORE despawning.
        if(all)Broadcast(Op.MorningKnockout,WriteEvent);
        else if(attacker>0)Send(attacker,Op.MorningKnockout,WriteEvent);
        if(all || attacker==0)ApplyMorningKnockout(clock,home,all);
        if(all)Game.BroadcastClockState();
        return false;
    }

    static void ReceiveMorningKnockout(int peer,BinaryReader reader)
    {
        if(peer!=0 || !Visiting)return;
        int serial=reader.ReadInt32(),day=reader.ReadInt32(),chapter=reader.ReadInt32(),hideout=reader.ReadInt32();
        bool all=reader.ReadBoolean();
        var clock=Singleton<Controller>.Instance;
        if(!clock || clock.day!=day || serial<=receivedMorningEvent)return;
        receivedMorningEvent=serial;
        refusedDay=day;
        var home=Player.Instance.whereAmI?.bigLocation;
        bool Match(Location l)=>l && l.playerBase && l.chapterId==chapter && l.hideoutId==hideout;
        if(!Match(home))
        {
            home=null;
            var world=Singleton<WorldGenerator>.Instance;
            if(world && world.locations!=null)
                foreach(var l in world.locations)if(Match(l)){home=l;break;}
        }
        ApplyMorningKnockout(clock,home,all);
    }

    static void EndTraderKnockout(Player __instance)
    {
        if(knockedByTrader==__instance)knockedByTrader=null;
    }

    static void ApplyMorningKnockout(Controller clock,Location home,bool all)
    {
        var p=Player.Instance;
        try
        {
            // A previous attacker can already have returned to the counter.
            // Return pending goods while the vendor's inventory is still alive.
            InterruptMarket(p,all ? home : null);
            // Pellets, or a final strike during another player's blackout, must
            // not start a second copy of the same transition / delayed lieDown.
            if(knockedByTrader!=p || (Time.time>=lieDownDue && !p.endingSleep && !Core.EnteringDream))
            {
                knockedByTrader=p;
                lieDownDue=Time.time+3.05f;
                p.special_onKillNightTrader();
            }
        }
        finally
        {
            if(all)
            {
                if(Hosting)Singleton<Flags>.Instance.setFlag("nightTrader_killedYesterday",true);
                if(clock.isAfterNight)clock.endAfterNight(true);
                else if(p.effects.hasEffectType(CharacterEffectType.timeFreeze))clock.removeAfterNightEffect();
                if(home && home.trader)home.despawnTrader();
            }
        }
    }
}
