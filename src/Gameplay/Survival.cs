// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether;
internal static partial class Fix
{
    static bool shedding;
    static Vector3? firstSafeSpot;
    static string firstSafeArea;
    static bool lastPinned;
    static void InstallSurvival()
    {
        Hook(typeof(Player),"getHit",nameof(WhileDown),rewrite:nameof(GuardPrologueHit),args:new[]{typeof(float),typeof(Transform),typeof(bool),
            typeof(bool),typeof(bool),typeof(bool),typeof(bool),typeof(bool),typeof(bool)});
        Hook(typeof(Player),"getHitByShadow",nameof(ShadowWhileDown));
        Hook(typeof(MeleeSensor),"OnSpawned",after:nameof(NewSwing));
        Hook(typeof(MeleeSensor),"FixedUpdate",nameof(CheckSwing));
        Hook(typeof(Player),"spawnBullet",rewrite:nameof(BulletPath));
    }
    static void ClearSurvival()
    {
        shedding=lastPinned=false;
        firstSafeSpot=null; firstSafeArea=null;
        gunLimits.Clear();
    }
    internal static void SendRound(int peer, int round) =>
        Send(peer,Op.DownRound,w=>w.Write(round));
    internal static bool ReportWounds(int round,float amount) =>
        Send(0,Op.DownDamage,w=>{w.Write(round);w.Write(amount);});

    static void SurvivalFrame()
    {
        if (!Underway || DarkwoodDownedPatch.AllDowned) return;
        var p=Player.Instance;
        bool pinned=DarkwoodDownedPatch.LocalDowned;
        if (!pinned && p.alive && !p.endingSleep && !Core.forbidInputs && !Core.Paused &&
            !Singleton<Dreams>.Instance.dreaming && !Singleton<OutsideLocations>.Instance.playerInOutsideLocation &&
            firstSafeArea!=Game.CurrentScene)
        {
            firstSafeSpot=p.transform.position;
            firstSafeArea=Game.CurrentScene;
        }
        if (pinned && !Core.Paused && Time.timeScale>0)
        {
            // Pinned characters do not run Player.getMoveSpeed (native poison floors).
            var floor=p.ground;
            if (lastPinned && floor && !floor.ignorePlayer && floor.damage>0 &&
                !(floor.damageType==DamageType.poison && p.poisonImmunity))
                Game.Combat.WoundLocal(floor.damage*Time.deltaTime);
            if (Visiting) Game.Combat.SendWounds();
        }
        lastPinned=pinned;
    }
    static bool WhileDown(Player __instance,float __0,bool __5)
    {
        if (!DarkwoodDownedPatch.LocalDowned || __instance!=Player.Instance) return true;
        if (DarkwoodDownedPatch.AllDowned || !Playing || __instance.invulnerable || !(__0>0)) return false;
        float amount=__0;
        if (__5)
        {
            float armor=__instance.armorModifier;
            amount *= (armor==0 ? 1f:armor)*(1f-__instance.itemArmorValue);
            __instance.Hotbar.damageArmorItems(__0);
        }
        Game.Combat.WoundLocal(amount);
        return false;
    }
    static bool ShadowWhileDown(Player __instance,float __0) => WhileDown(__instance,__0,false);
    internal static void DropCarried(Player p)
    {
        if (!p || p!=Player.Instance || shedding || !Underway) return;
        shedding=true;
        try
        {
            int n=0;
            var held=Singleton<Controller>.Instance.pickedUpItem;
            if (!InvItemClass.isNull(held) && !p.Hotbar.slots.Concat(p.Inventory.slots).Any(s=>ReferenceEquals(s.invItem,held)))
            {
                p.spawnDroppedInvItem(held);
                n++;
            }
            foreach(var slot in p.Hotbar.slots.Concat(p.Inventory.slots).ToArray())
            {
                var it=slot?.invItem;
                if(InvItemClass.isNull(it) || it==p.fists) continue;
                try
                {
                    // Same commit, inventory snapshot and exclusive pickup as an intentional drop.
                    var ground=p.spawnDroppedInvItem(it);
                    if(!ground) continue;
                    if(ReferenceEquals(it,slot.invItem)) slot.removeItem();
                    n++;
                }
                catch(Exception ex) { Warning("Dropping carried stack",ex); }
            }
            p.refreshRecipes();
            if(Visiting) PushBag();
            Log.LogInfo($"[RESCUE] Shared drops={n} pos={p.transform.position}");
        }
        catch(Exception ex){Warning("Dropping backpack",ex);}
        finally {shedding=false;}
    }
    internal static void PlaceAtHome(Player p)
    {
        var outside=Singleton<OutsideLocations>.Instance;
        if(outside && outside.playerInOutsideLocation) outside.onPlayerDeath();
        var oven=p.experienceMachine;
        var home=oven ? oven.transform.GetLocation() : null;
        var world=Singleton<WorldGenerator>.Instance;
        if ((!home || !home.playerSpawn) && world && world.playerBase)
            home=world.playerBase.GetComponent<Location>();
        Vector3? dest=home && home.playerSpawn ? home.playerSpawn.transform.position : 
            firstSafeArea==Game.CurrentScene ? firstSafeSpot : null;
        // No shared NPC reset, clock change, trap destruction or global save for one death.
        if(dest.HasValue) p.teleportTo(dest.Value,Quaternion.Euler(90,0,0));
        else if(oven) p.transportToRandomSpawnPoint();
        else Log.LogWarning("[RESCUE] No home spawn in scripted area. Revived in place.");
        if(Visiting) ReportEntrance();
        CaptureCharacter(true);
    }

    // In dream_tutorial_01 the original game exits the dream on a single
    // hit > 15 *before* testing HP. Only a player-on-player hit must skip
    // this condition. Damage, armor, death and the scripted attack stay native.
    [ThreadStatic] static bool receivingPlayerHit;
    static bool IsScriptedDreamHit(string location,string tutorial) =>
        !receivingPlayerHit && location == tutorial;
    static IEnumerable<CodeInstruction> GuardPrologueHit(IEnumerable<CodeInstruction> source)
    {
        bool tutorial = false;
        int changed = 0;
        foreach (var instruction in source)
        {
            if (tutorial && instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo method &&
                method.DeclaringType == typeof(string) && method.Name == "op_Equality")
            {
                instruction.operand=AccessTools.DeclaredMethod(typeof(Fix),nameof(IsScriptedDreamHit));
                changed++;
            }
            tutorial=instruction.opcode == OpCodes.Ldstr && Equals(instruction.operand,"dream_tutorial_01");
            yield return instruction;
        }
        if(changed!=1)throw new InvalidProgramException("Unexpected prologue damage branch in Player.getHit.");
    }
    static bool ApplyPartyDamage(float damage,bool pvp)
    {
        var p=Player.Instance;
        if(!p || !(damage>0) || !Finite(damage))return false;
        bool previous=receivingPlayerHit,wasDown=DarkwoodDownedPatch.LocalDowned;
        float before=p.health;
        try { receivingPlayerHit=pvp; p.getHit(damage); }
        finally { receivingPlayerHit=previous; }
        bool changed=wasDown!=DarkwoodDownedPatch.LocalDowned || p.health!=before;
        if(pvp && StoryScene)
            Log.LogInfo($"[Together] Prologue PvP damage={damage:F1} hp={before:F1}->{p.health:F1} down={DarkwoodDownedPatch.LocalDowned} allDown={DarkwoodDownedPatch.AllDowned}");
        return changed;
    }
    internal static void DeliverStrike(int target,float damage,bool pvp=false)
    {
        if(!Hosting || !(damage>0) || float.IsInfinity(damage) || !Playing || DarkwoodDownedPatch.AllDowned) return;
        Vector3 at=default;
        bool audible=pvp && TryBody(target,out at);
        if(target==0)
        {
            if(!ApplyPartyDamage(damage,pvp))return;
        }
        else if(Game.Combat.IsDown(target))
        {
            // A guest's armour and its durability live on that guest. Run the
            // same getHit -> WhileDown path once, then return the net wound via
            // DownDamage. Only the host decides death, rescue and timeout.
            if(!Game.Combat.TryDownRound(target,out var round))return;
            int serial=Game.Combat.NextDownHit();
            if(!Send(target,Op.HitPlayer,w=>{w.Write(damage);w.Write(pvp);w.Write(round);w.Write(serial);}))return;
        }
        else if(!Send(target,Op.HitPlayer,w=>{w.Write(damage);w.Write(pvp);}))return;
        if(audible)PlayerContactSound(target,at);
    }
    static void SurvivalPacket(int peer, Op op, BinaryReader f)
    {
        if(DarkwoodDownedPatch.AllDowned) return;
        if (Visiting && peer==0)
        {
            if (op==Op.DownRound) Game.Combat.ConfirmRound(f.ReadInt32());
            if (op==Op.HitPlayer)
            {
                float damage=f.ReadSingle();
                bool pvp=f.ReadBoolean();
                long extra=f.BaseStream.Length-f.BaseStream.Position;
                if(extra!=0 && (extra!=8 || !Game.Combat.AcceptDownHit(f.ReadInt32(),f.ReadInt32())))return;
                ApplyPartyDamage(damage,pvp);
            }
            return;
        }
        if(!Hosting || peer<=0 || !Live(Game).Contains(peer)) return;
        if(op==Op.DownDamage){ Game.Combat.ReceiveWounds(peer,f.ReadInt32(),f.ReadSingle()); return; }
        if((op!=Op.FireRay && op!=Op.UnarmedSwing) || Game.Combat.IsDown(peer) || !HasReport(peer,AreaKey(),false)) return;
        var dir=new Vector3(f.ReadSingle(),0,f.ReadSingle());
        if(!(dir.sqrMagnitude>.8f && dir.sqrMagnitude<1.2f))return;
        dir.Normalize();
        if(!TryBody(peer,out var source))return;
        if(op==Op.UnarmedSwing)
        {
            if(!Game.Combat.TryConsumeAttack(peer,.30f))return;
            var fists=Player.Instance.fists;
            if(InvItemClass.isNull(fists) || !fists.baseClass.isMelee)return;
            int damage=fists.getModdedDamage(fists.baseClass.damage);
            var visitor=CurrentVisitor();
            if(visitor && Game.Combat.ResolveMeleeTarget(source,dir)!=visitor)visitor=null;
            if(!PeerSwing(peer,source,dir,damage,visitor) && visitor)
                visitor.getHit(damage,Game.Combat.GetAttackAnchor(peer,source).transform,false,true,true);
        }
        else FireFromPeer(peer,source,dir,f.ReadBoolean(),f.ReadInt32());
    }

    sealed class SwingWindow { internal readonly HashSet<int> Hit=new(); }
    static readonly ConditionalWeakTable<MeleeSensor,SwingWindow> currentSwing=new();
    static void NewSwing(MeleeSensor __instance) => currentSwing.Remove(__instance);
    static bool TryBody(int id,out Vector3 position)
    {
        position=default;
        if(id==0 && Hosting){position=Player.Instance.transform.position;return true;}
        if(Hosting && (!Live(Game).Contains(id) || !HasReport(id,AreaKey(),false))) return false;
        if(!Game.Players.RemotePlayers.TryObserve(id,out var t,out _,out var age) || age>1f)return false;
        position=t.position;
        return true;
    }

    static void CheckSwing(MeleeSensor __instance)
    {
        var s=__instance;
        if(!Underway || Core.Paused || DarkwoodDownedPatch.LocalDowned || DarkwoodDownedPatch.AllDowned ||
            !s || s.type!=MeleeSensor.MeleeSensorType.player || s.damage<=0 ||
            s.attackerTransform!=Player.Instance.transform) return;
        var hit=currentSwing.GetValue(s,_=>new SwingWindow()).Hit;
        var p=Player.Instance;
        if(Visiting)
        {
            // Equipped guest weapons already pass through HandleAttackRequest.
            if(p.currentItem==p.fists && hit.Add(-1))
            {
                var dir=s.transform.up;
                Send(0,Op.UnarmedSwing,w=>{w.Write(dir.x);w.Write(dir.z);});
            }
            return;
        }
        var shape=p.GetComponent<Collider>();
        var sensor=s.GetComponent<Collider>();
        if(!sensor || !shape || !sensor.enabled)return;
        foreach(int peer in Live(Game).ToArray())
        {
            if (hit.Contains(peer) || !TryBody(peer,out var target) ||
                !Game.Combat.CanBeHit(peer)) continue;
            target.y=p.transform.position.y;
            if(!Physics.ComputePenetration(sensor,sensor.transform.position,sensor.transform.rotation,
                shape,target,p.transform.rotation,out _,out _))continue;
            if(Physics.Linecast(p.transform.position,target,16809985))continue;
            hit.Add(peer);
            DeliverStrike(peer,(int)(s.damage*p.strengthModifier),true);
            if(!InvItemClass.isNull(p.currentItem) && p.currentItem!=p.fists && p.currentItem.baseClass.isMelee)
                p.currentItem.drainDurability(s.itemDurabilityDrain*p.strengthModifier);
        }
    }

    // Guest melee arrives here only after host inventory and cooldown checks.
    internal static bool PeerSwing(int peer,Vector3 origin,Vector3 direction,int damage,Component other=null)
    {
        if(!Underway || !Hosting || damage<=0 || Game.Combat.IsDown(peer) || Core.Paused ||
            DarkwoodDownedPatch.AllDowned || !HasReport(peer,AreaKey(),false))return false;
        int chosen=-1;
        float best=other?Mathf.Min(10000f,Dist2(origin,other.transform.position)):10000f;
        void Test(int id)
        {
            if(id==peer || !TryBody(id,out var target) || !Game.Combat.CanBeHit(id))return;
            target.y=origin.y;
            var delta=target-origin;
            if(delta.sqrMagnitude>best || (delta.sqrMagnitude>1f && Vector3.Dot(delta.normalized,direction)<.3f) ||
                Physics.Linecast(origin,target,16809985))return;
            best=delta.sqrMagnitude;chosen=id;
        }
        Test(0);
        foreach(int id in Live(Game))Test(id);
        if(chosen<0)return false;
        DeliverStrike(chosen,damage,true);
        return true;
    }
    // Use each bullet's native spread and the distance to the first solid object.
    static IEnumerable<CodeInstruction> BulletPath(IEnumerable<CodeInstruction> source)
    {
        var cast=AccessTools.Method(typeof(Physics),"Raycast",new[]{typeof(Vector3),typeof(Vector3),
            typeof(RaycastHit).MakeByRefType(),typeof(float),typeof(int)});
        foreach(var op in source)
        {
            if(op.Calls(cast))op.operand=AccessTools.DeclaredMethod(typeof(Fix),nameof(CastBullet));
            yield return op;
        }
    }
    static float BodyRadius()
    {
        var shape=Player.Instance.GetComponent<Collider>();
        if(!shape)return 16;
        var size=shape.bounds.extents;
        return Mathf.Clamp(Mathf.Max(size.x,size.z),10,29);
    }
    static int Closest(int owner,Vector3 origin,Vector3 dir,ref float distance)
    {
        int selected=-1;
        float radius=BodyRadius(),previous=distance;
        void Candidate(int id)
        {
            if(id==owner || !TryBody(id,out var target))return;
            var delta=target-origin;delta.y=0;
            float along=Vector3.Dot(delta,dir);
            float rest=radius*radius-delta.sqrMagnitude+along*along;
            if(along<=0 || rest<0)return;
            float near=Mathf.Max(0,along-Mathf.Sqrt(rest));
            if(near>=previous)return;
            selected=id;previous=near;
        }
        Candidate(0);
        if(Hosting) foreach(int id in Live(Game))Candidate(id);
        else foreach(int id in radioNames.Keys)if(id!=0)Candidate(id);
        distance=previous;
        return selected;
    }
    static bool CastBullet(Vector3 start,Vector3 dir,out RaycastHit hit,float range,int mask)
    {
        bool blocked=Physics.Raycast(start,dir,out hit,range,mask);
        if(!Underway || DarkwoodDownedPatch.AllDowned || DarkwoodDownedPatch.LocalDowned)return blocked;
        var p=Player.Instance;
        var weapon=p.currentItem;
        if(InvItemClass.isNull(weapon) || !weapon.baseClass.isFirearm)return blocked;
        float dist=blocked?hit.distance:range;
        int target=Closest(Game.LocalPeerId,start,dir,ref dist);
        // Only forward an extra ray if this client's first obstacle is the
        // merchant. Normal guest gunfire against other NPCs stays untouched.
        bool merchant=target<0 && Visiting && blocked && ShotVisitor(hit);
        if(target<0 && !merchant)return blocked;
        if(Hosting)
        {
            if(Game.Combat.CanBeHit(target)) DeliverStrike(target,weapon.baseClass.damage,true);
        }
        else
        {
            int index=p.Hotbar.slots.FindIndex(s=>ReferenceEquals(s.invItem,weapon));
            bool hot=index>=0;
            if(!hot)index=p.Inventory.slots.FindIndex(s=>ReferenceEquals(s.invItem,weapon));
            if(index<0)return blocked;
            if(merchant)PushBag();
            Send(0,Op.FireRay,w=>{w.Write(dir.x);w.Write(dir.z);w.Write(hot);w.Write(index);});
        }
        return merchant;
    }
    sealed class GunLimit {internal float Next, Volley; internal int Left;}
    static readonly Dictionary<int,GunLimit> gunLimits=new();
    static void FireFromPeer(int peer,Vector3 origin,Vector3 dir,bool hot,int index)
    {
        if(index<0 || !Game.Players.TryGetInventory(peer,out var shadow) ||
           !shadow.TryPeek(hot,index,-1,out var item))return;
        var gun=DarkwoodInventoryAdapter.Restore(item.Type,item.Durability,item.Amount,
            (InvItem.ModifierQuality)item.Quality,item.Recipe,item.Equipment)?.baseClass;
        if(gun==null || !gun.isFirearm || gun.damage<=0)return;
        if(!gunLimits.TryGetValue(peer,out var gate))gunLimits[peer]=gate=new GunLimit();
        if(Now>=gate.Next)
        {
            gate.Next=Now+Mathf.Max(.04f,gun.fireRate*.8f);
            gate.Left=Mathf.Clamp(gun.projectileAmount,1,64);
            gate.Volley=Now+.055f;
        }
        if(gate.Left<=0 || Now>gate.Volley)return;
        gate.Left--;
        var start=origin+dir;
        bool blocked=Physics.Raycast(start,dir,out var obstacle,1000f,18909185);
        float distance=blocked?obstacle.distance:1000f;
        int target=Closest(peer,start,dir,ref distance);
        if(target>=0 && Game.Combat.CanBeHit(target)) DeliverStrike(target,gun.damage,true);
        else if(target<0 && blocked)
        {
            var trader=ShotVisitor(obstacle);
            if(trader)trader.getHit(gun.damage,Game.Combat.GetAttackAnchor(peer,origin).transform,false,true,true);
        }
    }
}
