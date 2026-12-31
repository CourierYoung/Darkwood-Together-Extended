// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // A level is consumed by the native skill screen. Persist its dream separately
        // until that character wakes up. Guests who just came along keep their own deck.
        static readonly int[] dreamLevels={2,3,5,6,7};
        static float earliestDream,checkOvens;
        static int jointLevel;
        static bool earnedHere;
        static string jointName="";
        static void ClearJointDream()
        {
            earliestDream=checkOvens=0;jointLevel=0;earnedHere=false;jointName="";
        }
        static void InstallJointDreams()
        {
            Hook(typeof(Dreams),"endDreaming",rewrite:nameof(FilterDreamRewards));
        }
        internal static void TouchOven(string key)
        {
            if(localGrowth==null || localGrowth.Pending==0 || jointLevel!=0 || !StovePosition(key,out _))return;
            localGrowth.Stove=key;earliestDream=Now+1f;
            CaptureCharacter(true);
        }
        internal static bool EarnDream(string stove)
        {
            if(Hosting)EnsureHostGrowth();
            var p=Player.Instance;
            if(!p || !dreamLevels.Contains(p.currentLevel) || localGrowth==null)return false;
            if(!StovePosition(stove,out _))
            {
                var pos=p.transform.position;
                stove=$"stove:{Mathf.RoundToInt(pos.x)}:{Mathf.RoundToInt(pos.z)}";
            }
            var g=localGrowth;
            g.Pending|=(byte)(1<<p.currentLevel);
            g.Earned|=g.Pending;
            g.Stove=stove;
            choosingTrait=false;
            earliestDream=Now+1f;
            CaptureCharacter(true);
            Tip("Dream queued. Gather at the oven after choosing skills.");
            return true;
        }
        static bool StovePosition(string value,out Vector3 point)
        {
            point=default;
            var a=value?.Split(':');
            if(a==null || a.Length!=3 || a[0]!="stove" || !int.TryParse(a[1],out int x) || !int.TryParse(a[2],out int z))return false;
            point=new Vector3(x,0,z);
            return point.sqrMagnitude<1e14f;
        }
        static bool HasDream(Growth g,int level) => (g.Pending & (1<<level))!=0;
        static bool EligibleDream(DreamPreset preset,Growth owner,int level)
        {
            if(!preset)return false;
            if(level==2)return preset.name=="dream_bunker_underground_01";
            if(!preset.isRandomDream || owner.Visited.Contains(preset.name) ||
               preset.isBackerContent && (!Core.currentProfile.backerOnlyContent || owner.Level<5))return false;
            var chapter=Singleton<WorldGenerator>.Instance.chapterID;
            if(!(chapter==1?preset.chapter1:preset.chapter2))return false;
            return owner!=localGrowth || Singleton<Dreams>.Instance.presetList.Any(p=>p && p.name==preset.name);
        }
        static void TryJointDream()
        {
            if(Now<checkOvens || Now<earliestDream || jointLevel!=0 || !Hosting || Connected.Count==0 ||
               Core.loadingGame || Core.forbidInputs || !Game.CanStartJointDream || heldScene || TutorialActive || !Player.Instance ||
               Player.Instance.inEpilogue || !Singleton<WorldGenerator>.Instance)return;
            checkOvens=Now+.2f;
            var d=Singleton<Dreams>.Instance;
            if(!d || d.disabled || d.dreaming || d.switchingDream || d.dreamPrepared || d.wantToDream ||
               d.currentTransition && d.currentTransition.isPlaying || Singleton<OutsideLocations>.Instance?.loading==true)return;
            if(!partyGrowth.Values.Any(g=>g.Pending!=0))return;
            var roster=partyGrowth.Where(x=>x.Value.Pending!=0 && (x.Key==0 || Live(Game).Contains(x.Key)))
                .OrderBy(x=>x.Key).ToArray();
            // Oldest level first. Two people earning the same dream together
            // share one instance, but a different pending level is never discarded.
            foreach(int level in dreamLevels)
            foreach(var a in roster)
            {
                var g=a.Value;
                if(!HasDream(g,level) || !StovePosition(g.Stove,out var at) ||
                   !AudioAt(a.Key,out var feet) || Dist2(feet,at)>GatherRadius*GatherRadius)continue;
                var options=d.allPresets.Where(x=>EligibleDream(x,g,level) &&
                    Application.CanStreamedLevelBeLoaded(PartyLocationPatch.SceneName(x.name))).ToList();
                if(options.Count==0)continue;
                var choice=options.Find(x=>g.ReservedLevel==level && x.name==g.ReservedDream);
                if(!choice)choice=options[UnityEngine.Random.Range(0,options.Count)];
                var owners=new HashSet<int>();
                foreach(var pair in roster)
                {
                    var other=pair.Value;
                    if(other.Stove!=g.Stove || !HasDream(other,level) || !EligibleDream(choice,other,level) ||
                       other.ReservedLevel==level && other.ReservedDream!=choice.name && pair.Key!=a.Key)continue;
                    owners.Add(pair.Key);
                }
                if(owners.Count==0)continue;
                if(!ConfirmAt(Meeting.Oven,at,level))return;
                EndCheckpoint(Meeting.Oven);
                foreach(var id in owners)
                {
                    var record=partyGrowth[id];
                    record.ReservedLevel=(byte)level;record.ReservedDream=choice.name;
                    WriteRecord(id,record.Encode());
                }
                Log.LogInfo($"[Together] Starting joint dream {choice.name}, level {level}, recipients {string.Join(",",owners)}.");
                Game.StartJointDream(level,choice.name,owners);
                return;
            }
        }
        internal static void BindJointDream(InstanceMessage m)
        {
            var token=m.Entrance.Split(':');
            if(token.Length!=4 || !int.TryParse(token[2],out var level) || !dreamLevels.Contains(level))
                throw new InvalidDataException("Invalid group dream.");
            jointLevel=level;jointName=m.Destination;
            earnedHere=token[3]=="owner" && localGrowth!=null && HasDream(localGrowth,level);
            if(!earnedHere)return;
            localGrowth.ReservedLevel=(byte)level;localGrowth.ReservedDream=jointName;
            Singleton<Dreams>.Instance.presetList.RemoveAll(p=>p && p.isRandomDream && p.name==m.Destination);
        }
        static void RestoreDreamDeck(Growth g,Dreams d)
        {
            if(!d || !Visiting && !CoopSaves.IsGuest)return;
            d.presetList.RemoveAll(p=>p && p.isRandomDream);
            foreach(var p in d.allPresets)
                if(p && p.isRandomDream && !g.Visited.Contains(p.name) && !d.presetList.Any(x=>x && x.name==p.name))
                    d.presetList.Add(p);
            if(g.ReservedLevel!=0 && d.preset && d.preset.name==g.ReservedDream && (d.dreaming || d.dreamPrepared))
            {
                jointLevel=g.ReservedLevel;jointName=g.ReservedDream;earnedHere=true;
            }
        }
        static void FinishJointDream(Dreams d)
        {
            if(!d || d.dreaming || d.switchingDream || d.dreamPrepared || jointLevel==0)return;
            if(earnedHere && localGrowth!=null)
            {
                var g=localGrowth;
                if(!g.Visited.Contains(jointName))g.Visited.Add(jointName);
                g.Pending=(byte)(g.Pending & ~(1<<jointLevel));
                g.ReservedLevel=0;g.ReservedDream="";
                if(g.Pending==0)g.Stove="";
            }
            Log.LogInfo($"[Together] Finished joint dream {jointName}, level {jointLevel}, earned here {earnedHere}.");
            jointLevel=0;jointName="";earnedHere=false;earliestDream=Now+2f;
            nextGrowth=0;
        }
        static IEnumerable<CodeInstruction> FilterDreamRewards(IEnumerable<CodeInstruction> instructions)
        {
            var grant=AccessTools.Method(typeof(Inventory),"addItemTypeToPlayer");
            int sites=0;
            foreach(var op in instructions)
            {
                if(op.Calls(grant))
                {
                    op.opcode=OpCodes.Call;
                    op.operand=AccessTools.Method(typeof(Fix),nameof(DreamReward));
                    sites++;
                }
                yield return op;
            }
            if(sites!=1)throw new InvalidOperationException("Unrecognized dream reward sequence.");
        }
        static InvItemClass DreamReward(Inventory destination,string type,int amount,bool allowDrop)
        {
            if(jointLevel!=0 && !earnedHere)return null;
            return destination.addItemTypeToPlayer(type,amount,allowDrop);
        }
    }
}
