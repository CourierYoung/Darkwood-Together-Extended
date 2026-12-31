// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        sealed class EnemyStats
        {
            internal EnemyKind Kind;
            internal float Original, Applied, OriginalPreDeath;
            internal int Damage=100;
        }

        // StateA and StateB are unused for Characters. They travel with current
        // HP even for late joins and wake-ups. Don't use them for props or doors.
        [StructLayout(LayoutKind.Explicit)]
        struct HealthBits
        {
            [FieldOffset(0)] internal int Bits;
            [FieldOffset(0)] internal float Number;
        }

        static readonly Dictionary<Character,EnemyStats> enemies=new Dictionary<Character,EnemyStats>();
        static readonly List<Character> staleEnemies=new List<Character>();
        static float nextEnemyCleanup;
        static bool difficultyLoaded;
        static void InstallEnemyHooks()
        {
            var hitArgs=new[]{typeof(float),typeof(Transform),typeof(bool),typeof(bool),typeof(bool),
                typeof(bool),typeof(bool),typeof(bool),typeof(bool)};
            Hook(typeof(Character),"init",after:nameof(EnemySpawned));
            Hook(typeof(Character),"getHit",before:nameof(EnemySpawned),args:hitArgs);
            Patch(AccessTools.Constructor(typeof(Character.SaveState),new[]{typeof(Character)}),
                after:nameof(WriteNormalHealth));
            Hook(typeof(Character.SaveState),"loadValues",before:nameof(BeforeEnemyLoad),after:nameof(AfterEnemyLoad));
            Hook(typeof(DarkwoodEntityStateAdapter),"Capture",after:nameof(SendEnemyStats));
            Hook(typeof(DarkwoodEntityStateAdapter),"Apply",before:nameof(ReceiveEnemyStats));
            Hook(typeof(MeleeSensor),"OnTriggerEnter",rewrite:nameof(ScaleDirectHits));
            Hook(typeof(Flier),"Update",rewrite:nameof(ScaleDirectHits));
            Hook(typeof(Explodes),"explode",rewrite:nameof(ScaleDirectHits));
            Hook(typeof(Player),"getHit",before:nameof(ScaleEnemyProjectile),args:hitArgs);
        }

        static void EnemySettingsFrame()
        {
            if(Hosting && Playing && !difficultyLoaded)
            {
                difficultyLoaded=true;
                if(enemyRates.Count>0) RefreshEnemyStats();
            }
            if(CoopMenu.instance && CoopMenu.instance.ReadingEnemyList)
            {
                if(ReadingEnemies)ReadNextPrefab();
                CoopMenu.instance.RefreshEnemyList();
            }
            if(enemies.Count==0 || Now<nextEnemyCleanup)return;
            nextEnemyCleanup=Now+8;
            staleEnemies.Clear();
            foreach(var item in enemies)if(!item.Key)staleEnemies.Add(item.Key);
            foreach(var ch in staleEnemies)enemies.Remove(ch);
            staleEnemies.Clear();
        }

        static void RefreshEnemyStats()
        {
            if(!Hosting)return;
            foreach(var ch in UnityEngine.Object.FindObjectsOfType<Character>(true))
                if(ch && ch.initialized) ApplyEnemySettings(ch,true);
        }

        static void EnemySpawned(Character __instance)
        {
            if(enemyRates.Count==0 || !Hosting || !__instance || !__instance.initialized)return;
            ApplyEnemySettings(__instance,false);
        }
        static EnemyStats ApplyEnemySettings(Character ch,bool refresh)
        {
            if(!ch || !ch.alive || ch.dying || !Finite(ch.maxHealth) || ch.maxHealth<=0f)return null;
            if(enemies.TryGetValue(ch,out var stats))
            {
                if(!refresh && ch.maxHealth==stats.Applied)return stats;
                if(ch.maxHealth!=stats.Applied)stats.Original=ch.maxHealth;
            }
            else
            {
                if(enemyRates.Count==0)return null;
                var kind=ClassifyEnemy(ch);
                if(kind==null)return null;
                stats=new EnemyStats{Kind=kind,Original=ch.maxHealth,OriginalPreDeath=ch.preDeathMaxHealth};
                enemies.Add(ch,stats);
            }
            stats.Damage=EnemyRate(stats.Kind,false);
            ResizeEnemy(ch,stats,stats.Original*(EnemyRate(stats.Kind,true)/100f));
            return stats;
        }

        static void ResizeEnemy(Character ch,EnemyStats stats,float maximum)
        {
            if(!Finite(maximum) || maximum<=0f)return;
            stats.Applied=maximum;
            if(maximum==ch.maxHealth)return;
            var ratio=ch.maxHealth>0 ? Mathf.Clamp01(ch.health/ch.maxHealth) : 0f;
            if(ch.hasPreDeath && stats.Original>0)ch.preDeathMaxHealth=stats.OriginalPreDeath*(maximum/stats.Original);
            ch.maxHealth=maximum;
            ch.health=maximum*ratio;
        }
        static void WriteNormalHealth(Character.SaveState __instance,Character __0)
        {
            if(__0 && enemies.TryGetValue(__0,out var stats) && stats.Applied==__0.maxHealth &&
                stats.Applied>0 && stats.Applied!=stats.Original)
                __instance.health=stats.Original*Mathf.Clamp01(__instance.health/stats.Applied);
        }
        static void BeforeEnemyLoad(Character __0)
        {
            if(!__0 || !enemies.TryGetValue(__0,out var stats))return;
            if(__0.maxHealth==stats.Applied)
            {
                __0.maxHealth=stats.Original;
                if(__0.hasPreDeath)__0.preDeathMaxHealth=stats.OriginalPreDeath;
            }
            enemies.Remove(__0);
        }
        static void AfterEnemyLoad(Character __0)
        {
            if(__0 && __0.initialized && Hosting && enemyRates.Count>0)ApplyEnemySettings(__0,true);
        }
        static void RestoreEnemies()
        {
            foreach(var pair in enemies)
            {
                var ch=pair.Key;
                if(ch && ch.maxHealth==pair.Value.Applied)ResizeEnemy(ch,pair.Value,pair.Value.Original);
            }
            enemies.Clear();
            difficultyLoaded=false;
            catalogQueue.Clear();
            catalogPaths.Clear();
            pendingPrefab=null;
            enemyKinds.Clear();
        }
        static void SendEnemyStats(Component __1,ref EntityStateWire __result)
        {
            if(!(__1 is Character ch) || !ch || !Hosting || !ch.initialized || !ch.alive)return;
            if(enemyRates.Count==0 && !enemies.ContainsKey(ch))return;
            var stats=ApplyEnemySettings(ch,false);
            if(stats==null)return;
            var s=__result;
            var hp=new HealthBits{Number=ch.maxHealth};
            __result=new EntityStateWire(s.Value,s.Persistent,s.Kind,s.X,s.Y,s.Z,s.Qx,s.Qy,s.Qz,s.Qw,ch.health,
                hp.Bits,stats.Damage,s.Flags,s.Animation,s.Frame,s.Revision,s.Payloads);
        }
        static void ReceiveEnemyStats(Component __0,EntityStateWire __1)
        {
            if(!(__0 is Character ch) || !ch || !Visiting)return;
            if(__1.StateA==0 && __1.StateB==0)
            {
                if(enemies.TryGetValue(ch,out var prior) && (__1.Flags&1)!=0)
                {
                    ch.maxHealth=prior.Original;
                    if(ch.hasPreDeath)ch.preDeathMaxHealth=prior.OriginalPreDeath;
                    enemies.Remove(ch);
                }
                return;
            }
            float limit=new HealthBits{Bits=__1.StateA}.Number;
            if(!Finite(limit) || limit<=0 || __1.StateB<25 || __1.StateB>500)return;
            if(!enemies.TryGetValue(ch,out var stats))
                enemies[ch]=stats=new EnemyStats{Original=ch.maxHealth,OriginalPreDeath=ch.preDeathMaxHealth};
            if(ch.hasPreDeath && stats.Original>0)ch.preDeathMaxHealth=stats.OriginalPreDeath*(limit/stats.Original);
            stats.Applied=ch.maxHealth=limit;
            stats.Damage=__1.StateB;
            // Apply writes the authoritative health immediately after this prefix.
        }
        static float EnemyDamage(float original,Transform source)
        {
            if(original<=0 || !source || !source.TryGetComponent<Character>(out var ch))return original;
            if(!enemies.TryGetValue(ch,out var stats) && Hosting && enemyRates.Count>0)
                stats=ApplyEnemySettings(ch,false);
            return stats==null || stats.Damage==100 ? original : original*(stats.Damage/100f);
        }
        static void ScaleEnemyProjectile(ref float __0,Transform __1)
        {
            // Vanilla ranged attacks pass their owner. Poison, the floor, and
            // native melee calls with no owner must not be scaled here.
            if(__1)__0=EnemyDamage(__0,__1);
        }
        internal static float StrikeDamage(float original,MeleeSensor sensor) =>
            sensor && sensor.type==MeleeSensor.MeleeSensorType.character
                ? EnemyDamage(original,sensor.attackerTransform) : original;

        // Insert at player-only damage sites. Altering the sensor itself would
        // also boost damage to NPCs, doors and props.
        static float DirectDamage(float original,Component owner)
        {
            if(owner is MeleeSensor sensor)return StrikeDamage(original,sensor);
            if(owner is Explodes explosion)return EnemyDamage(original,explosion.objectThatSpawnedMe);
            return owner is Flier ? EnemyDamage(original,owner.transform) : original;
        }
        static IEnumerable<CodeInstruction> ScaleDirectHits(IEnumerable<CodeInstruction> input)
        {
            var scale=AccessTools.DeclaredMethod(typeof(Fix),nameof(DirectDamage));
            foreach(var ins in input)
            {
                if(ins.operand is MethodInfo m && (m.DeclaringType==typeof(Player) || m.DeclaringType==typeof(CharBase)) &&
                    (m.Name=="getHit" || m.Name=="getHitByShadow") && m.GetParameters().Length==1 &&
                    m.GetParameters()[0].ParameterType==typeof(float))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ins);
                    yield return new CodeInstruction(OpCodes.Call,scale);
                }
                yield return ins;
            }
        }
    }
}
