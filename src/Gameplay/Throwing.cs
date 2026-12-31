// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // The projectile and anything spawned on landing are a single use.
        // A replica must never leave an extra knife or a second piece of bait.
        static readonly ConditionalWeakTable<ThrownItem,SpentPlacement> spentThrows=new ConditionalWeakTable<ThrownItem,SpentPlacement>();
        static void PreventSalvage(GameObject g)
        {
            if(!g)return;
            var inv=g.GetComponent<Inventory>();
            var it=g.GetComponent<Item>();
            if(!inv && (!it || !it.invItem && !it.isDroppedItem))return;
            if(it)
            {
                it.invItem=null;
                it.isDroppedItem=false;
                it.isSelectable=false;
                it.disabled=true;
            }
            if(inv)
            {
                // Initialize editor stock now. Otherwise Start would repopulate
                // a lure's food slot on the frame after the collision.
                inv.init(true,false);
                if(inv.slots!=null)
                    foreach(var slot in inv.slots)
                        if(!InvItemClass.isNull(slot.invItem))slot.invItem.clear();
            }
        }
        static void Landed(GameObject obj,ThrownItem parent)
        {
            if(obj && parent && spentThrows.TryGetValue(parent,out _))PreventSalvage(obj);
        }
        static IEnumerable<CodeInstruction> Landing(IEnumerable<CodeInstruction> instructions)
        {
            foreach(var op in instructions)
            {
                yield return op;
                if(op.operand is MethodInfo fn && fn.DeclaringType==typeof(Core) && fn.Name=="AddPrefab" && fn.ReturnType==typeof(GameObject))
                {
                    yield return new CodeInstruction(OpCodes.Dup);
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return CodeInstruction.Call(typeof(Fix),nameof(Landed));
                }
            }
        }
        internal static void MarkEffectOnly(ThrownItem flight)
        {
            if(!flight)return;
            spentThrows.GetValue(flight,_=>new SpentPlacement());
            PreventSalvage(flight.gameObject);
        }
        sealed class Toss
        {
            internal ThrownItem WorldItem;
            internal string Type;
            internal int Owner, Serial;
            internal Vector3 From, Target;
            internal float Yaw;
            internal bool Drop, ReleaseOnAim;
        }
        static readonly Dictionary<int,int> lastToss=new Dictionary<int,int>();
        static void BeforeThrow(Player __instance,out Toss __state)
        {
            __state=null;
            if(!Underway || __instance!=Player.Instance || !__instance.heldItem)return;
            var item=__instance.currentItem;
            if(InvItemClass.isNull(item) || !item.baseClass.isThrowable || item.baseClass.isImportantItem)return;
            var ball=__instance.heldItem.GetComponent<ThrownItem>();
            if(!ball)return;
            if(Visiting)PushBag();
            __state=new Toss {WorldItem=ball,Type=item.type,Owner=Game.LocalPeerId,Serial=++nextId,From=__instance.transform.position,ReleaseOnAim=item.baseClass.dropOnReleaseAim};
        }
        static void AfterRelease(Player __instance,bool __0,Toss __state)
        {
            if(__state==null || __0 || !__state.ReleaseOnAim)return;
            __state.Drop=true;
            AfterThrow(__instance,__state);
        }
        static void AfterThrow(Player __instance,Toss __state)
        {
            var a=__state;
            if(a==null || !a.WorldItem || __instance.heldItem || (!a.Drop && !a.WorldItem.thrown))return;
            a.From=a.WorldItem.transform.position;
            a.Target=a.Drop?a.From:a.WorldItem.landTarget;
            a.Yaw=a.WorldItem.transform.eulerAngles.y;
            if(Hosting)RelayToss(a);
            if(Visiting)Send(0,Op.Throw,w=>WriteToss(w,a));
        }
        static void WriteToss(BinaryWriter w,Toss a)
        {
            w.Write(a.Owner);w.Write(a.Serial);w.Write(a.Type);w.Write(a.Drop);
            WritePos(w,a.From);WritePos(w,a.Target);w.Write(a.Yaw);
        }
        static void RelayToss(Toss a)
        {
            foreach(var other in Live(Game))
                if(other!=a.Owner)Send(other,Op.Throw,w=>WriteToss(w,a));
        }
        static void ReceiveToss(int peer,BinaryReader f)
        {
            var a=new Toss {Owner=f.ReadInt32(),Serial=f.ReadInt32(),Type=Short(f),Drop=f.ReadBoolean(),
                From=ReadPos(f),Target=ReadPos(f),Yaw=f.ReadSingle()};
            if(a.Owner<0 || a.Owner==Game.LocalPeerId || a.Serial<1 || !Finite(a.Yaw) || a.Type.Contains("/") ||
                lastToss.TryGetValue(a.Owner,out int last) && a.Serial<=last)return;
            var db=Singleton<ItemsDatabase>.Instance;
            if(!db || !db.itemsDict.ContainsKey(a.Type))return;
            var it=db.getItem(a.Type,false);
            if(!it || !it.isThrowable || it.isImportantItem || a.Drop && !it.dropOnReleaseAim)return;
            var prefab=it.item as GameObject;
            if(!prefab || !prefab.GetComponent<ThrownItem>() || !prefab.GetComponent<Rigidbody>())return;
            var delta=a.Target-a.From;
            if(delta.sqrMagnitude>400*400 || Mathf.Abs(delta.y)>50)return;
            if(peer!=0)
            {
                if(!Hosting || a.Owner!=peer || !Nearby(peer,a.From,300))return;
                var pack=Bag(peer)?.CaptureState(peer);
                if(pack==null || !pack.Value.Hotbar.Concat(pack.Value.Backpack).Any(i=>i.Type==a.Type && i.Amount>0))return;
            }
            lastToss[a.Owner]=a.Serial;
            var copy=Core.AddPrefab(prefab,a.From,Quaternion.Euler(90,a.Yaw,0),null,false);
            var flight=copy.GetComponent<ThrownItem>();
            var body=copy.GetComponent<Rigidbody>();
            var who=Game.Combat.GetAttackAnchor(a.Owner,a.From).transform;
            flight.objectThatSpawnedMe=who;
            // A mirrored projectile must never pay a second recovery or lodge
            // another copy of the original item in a corpse.
            if(it.recoverableAfterThrown || flight.stickOnCollide)
            {
                flight.stickOnCollide=false;
                flight.destroyOnLand=true;
            }
            MarkEffectOnly(flight);
            if(copy.GetComponent<Explodes>() is Explodes blast)blast.objectThatSpawnedMe=who;
            if(copy.GetComponent<Renderer>() is Renderer art)art.enabled=true;
            if(a.Drop)flight.dropMe();
            else
            {
                float distance=Mathf.Clamp(delta.magnitude,10,370);
                flight.landTarget=a.Target;
                body.drag=2;
                body.velocity=delta.normalized*(flight.initialVelocity==0?distance*2.5f:flight.initialVelocity);
                if(flight.initialRotationForce!=0)body.AddTorque(0,flight.initialRotationForce*1000f,0);
                flight.thrown=true;
                flight.setFallSpeed(distance);
            }
            if(peer!=0)RelayToss(a);
        }
    }
}
