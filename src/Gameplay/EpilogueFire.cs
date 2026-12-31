#nullable disable
using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;
using HarmonyLib;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        const string Torch="weapon_flamethrower_military";
        static readonly Character[] shells=new Character[2];
        static readonly GameEvents[] burns=new GameEvents[2];
        static GameEvents gainedTorch;
        static readonly Dictionary<int,float> nextImpact=new Dictionary<int,float>();
        static int heat,awaitHeat,ownEnding;
        static bool repeatDeath;
        static void InstallCrater()
        {
            Hook(typeof(Flame),"onCollideWith",nameof(PitImpact));
            Hook(Adapter("DarkwoodDownedPatch"),"InterceptActive",after:nameof(StoryDeath));
            Hook(Adapter("DarkwoodCombatService"),"OnLocalPlayerDowned",nameof(AllowRescue));
            Hook(typeof(Player),"die",nameof(PlayFinalMoment));
        }
        static void ResetCrater()
        {
            Array.Clear(shells,0,shells.Length);Array.Clear(burns,0,burns.Length);
            nextImpact.Clear();gainedTorch=null;
            heat=awaitHeat=ownEnding=0;repeatDeath=false;
        }
        static void PrepareCrater(Location loc)
        {
            if(Visiting && !Player.Instance.naked)Player.Instance.special_removeClothes();
            foreach(var e in loc.GetComponentsInChildren<GameEvents>(true))
            {
                if(e.name=="Istota_lv1_events")burns[0]=e;
                if(e.name=="Istota_lv2_events")burns[1]=e;
                if(e.name=="takeFlamethrowerFromMaciek_crater")gainedTorch=e;
            }
            foreach(var n in loc.GetComponentsInChildren<NPC>(true))
            {
                if(n.gameObject.name=="Istota_lv1")shells[0]=n.GetComponent<Character>();
                if(n.gameObject.name=="Istota_lv2")shells[1]=n.GetComponent<Character>();
            }
        }
        // Flame impacts use local collisions outside the regular gunfire messages. Send the layer.
        // The host checks range, story events, weapon data, and fire rate before applying damage.
        static bool PitImpact(Flame __instance,Transform __0,Collider __1,bool __2,List<Transform> ___transformsAlreadyCollidedWith)
        {
            if(!Visiting || !__instance || !__instance.isActive || !__0 || !__1 || FinalArea!=Pit ||
               Player.Instance.currentItem?.type!=Torch)return true;
            var target=__1.GetComponent<Character>()??__0.GetComponent<Character>();
            if(!target)return true;
            int i=Array.IndexOf(shells,target);
            if(i<0 || !target.alive)return true;
            if(!___transformsAlreadyCollidedWith.Contains(__0))
            {
                ___transformsAlreadyCollidedWith.Add(__0);
                Send(0,Op.PitHit,w=>{w.Write(++cutNumber);w.Write((byte)i);});
            }
            if(__2)__instance.stopEmission();
            return false;
        }
        static void CraterPacket(int peer,Op op,BinaryReader f)
        {
            if(FinalArea!=Pit || stagedEnding!=Singleton<Dreams>.Instance.dreamLocation)return;
            if(op==Op.PitView && peer==0 && Visiting)
            {
                awaitHeat|=f.ReadByte()&15;
                return;
            }
            if(op!=Op.PitHit || !Hosting || peer<=0 || !gainedTorch || !gainedTorch.fired || ownEnding>0)return;
            int seq=f.ReadInt32(),i=f.ReadByte();
            if(i>=shells.Length || seq<=0 || lastCut.TryGetValue(peer,out int last) && seq<=last)return;
            lastCut[peer]=seq;
            var target=shells[i];
            if(!target || !target.alive || !target.gameObject.activeInHierarchy || !Nearby(peer,target.transform.position,1550) ||
                nextImpact.TryGetValue(peer,out var limit) && Now<limit)return;
            var slot=Player.Instance.Hotbar.slots.Find(s=>!InvItemClass.isNull(s.invItem) && s.invItem.type==Torch);
            if(slot==null || !slot.invItem.baseClass.item)return;
            var weapon=slot.invItem.baseClass;
            var flame=(weapon.item as GameObject)?.GetComponent<Flame>()??(weapon.item as Component)?.GetComponent<Flame>();
            if(!flame || flame.contactDamage<1)return;
            nextImpact[peer]=Now+Mathf.Max(.02f,weapon.fireRate*.75f);
            target.getHit(flame.contactDamage,null,false,true,false,false,false,false,false);
        }
        // The two scripted deaths in the fire start a crawl and a camera transition.
        // Normal rescue would block both events. Keep it everywhere else.
        static bool InFinalFire()=>Game && (Hosting || Visiting) && FinalArea==Pit;
        static void StoryDeath(ref bool __result)
        {
            if(__result && InFinalFire())__result=false;
        }
        static bool AllowRescue()=>!InFinalFire();
        static bool PlayFinalMoment(Player __instance)
        {
            if(__instance!=Player.Instance || !InFinalFire())return true;
            if(repeatDeath){StopChasing(__instance);return true;}
            if(Visiting || __instance.startingCrawling || __instance.dying)
            {
                if(!__instance.dying && __instance.health<=0f)__instance.setHealth(1f);
                return false;
            }
            StopChasing(__instance);
            ownEnding=__instance.crawling?12:4;
            nextVisual=0;
            return true;
        }
        static void StopChasing(Player p)
        {
            // Setting enemies targeting a guest to idle removes them from the list immediately.
            // Iterate a stable copy to avoid invalid indexes stopping the fire.
            var attackers=p.charactersAttackingMe;
            if(p.crawling || p.dying || attackers==null || attackers.Count==0)return;
            var snapshot=attackers.ToArray();
            attackers.Clear();
            for(int i=snapshot.Length-1;i>=0;i--)
            {
                var enemy=snapshot[i];
                if(!enemy)continue;
                enemy.setBehaviour(Character.Behaviour.idle,true);
                if(enemy)enemy.aggressiveness=Aggressiveness.neutral;
            }
        }
        // The epilogue begins with a wake-up animation. Equipping the flamethrower too soon
        // can leave endingSleep set, making getHit ignore the flames indefinitely.
        static void FinishCraterWake()
        {
            var actor=Player.Instance;
            if(!actor || !actor.endingSleep || !actor.alive || actor.dying || actor.crawling ||
                actor.startingCrawling || actor.inDialogue || actor.gettingUpFromBed ||
                Core.forbidInputs || Core.EnteringDream || Core.Paused ||
                !actor.naked || actor.currentItem?.type!=Torch)return;
            var controller=Singleton<Controller>.Instance;
            var anim=actor.torsoAnimator;
            if(!controller || controller.playingCutscene || !anim || !anim.Library ||
                anim.Library.GetClipByName("Sleep")!=null || anim.CurrentClip?.name!="Idle")return;
            actor.onEndSleep();
        }
        static void CraterFrame()
        {
            FinishCraterWake();
            if(Hosting)
            {
                if(Live(Game).Count==0)return;
                int value=ownEnding;
                for(int i=0;i<2;i++)if(burns[i] && burns[i].fired)value|=1<<i;
                if(value==heat && Now<nextVisual)return;
                heat=value;nextVisual=Now+1;
                Broadcast(Op.PitView,w=>w.Write((byte)value));
                return;
            }
            if(!Visiting)return;
            for(int i=0;i<2;i++)
                if((awaitHeat&(1<<i))!=0 && burns[i] && !burns[i].fired)burns[i].fire();
            var p=Player.Instance;
            if(!p || p.dying || p.startingCrawling || (awaitHeat&4)==0)return;
            if(p.crawling && (awaitHeat&8)==0)return;
            if(!p.crawling && ownEnding!=0 || p.crawling && ownEnding==12)return;
            ownEnding=p.crawling?12:4;
            repeatDeath=true;
            try
            {
                if(p.crawling && p.health>0)p.setHealth(0);
                p.die();
            }
            finally{repeatDeath=false;}
        }
    }
}
