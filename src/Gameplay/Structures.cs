// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DarkwoodMultiplayerFramework.Core;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether
{
    public static partial class InventoryAccess
    {
        // A placed hazard can be fully functional without owning transferable materials.
        public static void MarkNoRecovery(Trigger trigger) => Fix.DisableRecovery(trigger);
        public static void MarkEffectOnly(ThrownItem item) => Fix.MarkEffectOnly(item);
    }

    internal static partial class Fix
    {
        static bool applyingBarrier;
        static void InstallStructures()
        {
            Hook(typeof(Inventory),"init",after:nameof(InitializedTrap));
            Hook(typeof(ThrownItem),"onCollide",rewrite:nameof(Landing));
            Hook(typeof(Player),"throwItem",nameof(BeforeThrow),nameof(AfterThrow));
            Hook(typeof(Player),"dropItem",nameof(BeforeThrow),nameof(AfterRelease));
            Hook(typeof(Door),"setBarricadeState",rewrite:nameof(NoSalvage));
            Hook(typeof(Door),"openThump",nameof(GuestRunsIntoDoor),args:new[]{typeof(Transform)});
            Hook(typeof(Player),"OnCollisionExit",nameof(LastFurnitureContact),args:new[]{typeof(Collision)});
            Hook(typeof(Window),"setBarricadeState",rewrite:nameof(NoSalvage));
            Hook(typeof(Door),"barricade",nameof(DoorBefore),nameof(DoorAfter));
            Hook(typeof(Window),"barricade",nameof(WindowBefore),nameof(WindowAfter));
        }
        static IEnumerable<CodeInstruction> NoSalvage(IEnumerable<CodeInstruction> instructions)
        {
            int matched=0;
            var add=AccessTools.Method(typeof(Inventory),"addItemTypeToPlayer");
            foreach(var op in instructions)
            {
                if(op.Calls(add))
                {
                    op.opcode=OpCodes.Call;
                    op.operand=AccessTools.Method(typeof(Fix),"NoBoardRefund");
                    matched++;
                }
                yield return op;
            }
            if(matched!=2)throw new InvalidOperationException("Unexpected barricade salvage routine.");
        }
        static InvItemClass NoBoardRefund(Inventory inv,string type,int amount,bool drop)
        {
            if(type=="wood" || type=="nail")return null;
            return inv.addItemTypeToPlayer(type,amount,drop);
        }

        // Replicate the result of the third hammer stroke. Replaying all three strokes
        // can charge a second player or complete a different job mid-animation.
        static int DoorPhase(Door door)=>door.destroyed?2:door.barricaded?1:0;
        static void DoorBefore(Door __instance,out int __state)=>__state=DoorPhase(__instance);
        static void WindowBefore(Window __instance,out int __state)=>__state=__instance.barricaded?1:0;
        static void DoorAfter(Door __instance,bool __0,int __state)
        {
            if(__0)BarrierChanged(__instance,__state,DoorPhase(__instance));
        }
        static void WindowAfter(Window __instance,bool __1,int __state)
        {
            if(__1)BarrierChanged(__instance,__state,__instance.barricaded?1:0);
        }
        static void BarrierChanged(Component target,int before,int after)
        {
            if(before==after || applyingBarrier || !Underway || World(Game).ApplyingRemote ||
                !World(Game).TryGetId(target,out var id))return;
            void WriteAction(BinaryWriter w){WriteKey(w,id);w.Write((byte)before);w.Write((byte)after);}
            if(Hosting)Broadcast(Op.Barrier,WriteAction);
            else if(Visiting)Send(0,Op.Barrier,WriteAction);
        }
        static void ReceiveBarrier(int peer,BinaryReader f)
        {
            var id=ReadKey(f);
            byte before=f.ReadByte(),after=f.ReadByte();
            if(before>2 || after>1 || after==before || before==2 && after!=0 ||
                !World(Game).TryGetComponent(id,out var obj) || !obj || !(obj is Window || obj is Door))return;
            Door door=obj as Door; Window window=obj as Window;
            int here=door?DoorPhase(door):window.barricaded?1:0;
            if(peer>0)
            {
                if(!Hosting || !Nearby(peer,obj.transform.position,380) || here!=before ||
                    window && before==2 || door && door.unbarricadable && after==1 ||
                    before==1 && !(door?door.playerBarricade:window.playerBarricade))return;
            }
            else if(!Visiting)return;
            var menu=Singleton<ConstructionMenu>.Instance;
            var old=menu?menu.currentConstruction:null;
            bool done=Player.Instance.doneBuilding;
            try
            {
                applyingBarrier=true;
                if(menu)menu.currentConstruction=null;
                // Remote state packets may already contain new logical flags. Rebuild
                // graphics and navigation using the native completion path as well.
                if(door)
                {
                    if(after==0 && before==1)
                    {
                        if(door.sprite1 && door.sprite1.CurrentSprite.name.EndsWith("_barricaded",StringComparison.Ordinal))
                            door.destroyBarricade(true);
                        else { door.barricaded=false; door.playerBarricade=false; door.barricadeHealth=0; }
                    }
                    else
                    {
                        door.destroyed=before==2;
                        door.playerBarricade=after==1;
                        door.barricadeState=3;
                        door.setBarricadeState();
                    }
                    door.barricadeState=0;
                }
                else
                {
                    if(after==1)
                    {
                        window.barricadeState=3;
                        window.setBarricadeState(0,false);
                        window.playerBarricade=true;
                    }
                    else window.destroyBarricade(true);
                    window.barricadeState=0;
                }
            }
            finally
            {
                if(menu)menu.currentConstruction=old;
                Player.Instance.doneBuilding=done;
                applyingBarrier=false;
            }
            if(peer>0)
            {
                foreach(var other in Connected)
                    if(other!=peer)Send(other,Op.Barrier,w=>{WriteKey(w,id);w.Write(before);w.Write(after);});
            }
        }

        const string SpentPrefix="dw22_no_materials_";
        sealed class SpentPlacement {}
        static readonly ConditionalWeakTable<Trigger,SpentPlacement> paidElsewhere=new ConditionalWeakTable<Trigger,SpentPlacement>();
        static string ExpenseFlag(int id) => SpentPrefix+(Core.currentProfile?.chapter??0)+"_"+id;

        internal static void DisableRecovery(Trigger t)
        {
            if(!t || !t.setByPlayer)return;
            paidElsewhere.GetValue(t,_=>new SpentPlacement());
            t.staysAfterTriggering=false;
            t.staysAfterDisarming=false;
            t.dontRemoveInventoryAfterTriggering=false;
            var obj=t.GetComponent<Item>();
            if(obj)
            {
                obj.invItem=null;
                obj.doesNotNeedItemToDisarm=true;
            }
            var bag=t.GetComponent<Inventory>();
            if(bag && bag.slots!=null)
                foreach(var slot in bag.slots) if(!InvItemClass.isNull(slot.invItem))slot.invItem.clear();
        }
        static bool IsSpentPlacement(Trigger t)
        {
            if(!t || !t.setByPlayer)return false;
            if(paidElsewhere.TryGetValue(t,out _))return true;
            int id=Core.getIDFrom(t.gameObject);
            if(id<=0 || !Singleton<Flags>.Instance || !Singleton<Flags>.Instance.isFlagTrue(ExpenseFlag(id),0,EqualsEnum.moreOrEqual))return false;
            DisableRecovery(t);
            return true;
        }
        static void InitializedTrap(Inventory __instance)
        {
            // Start can repopulate the prefab's scrap slot after placement.
            if(!__instance || __instance.invType!=Inventory.InvType.itemInv)return;
            var t=__instance.GetComponent<Trigger>();
            if(t && IsSpentPlacement(t))DisableRecovery(t);
        }
        static void SaveExpense(Trigger t)
        {
            int id=Core.getIDFrom(t.gameObject);
            var state=Singleton<Flags>.Instance;
            if(id<=0 || !state)return;
            // setFlag rejects names outside the vanilla database. SaveState serializes
            // this dictionary, and trap snapshots carry the marker to other peers.
            string key=ExpenseFlag(id);
            if(!state.flagsDict.TryGetValue(key,out var flag))
                state.flagsDict[key]=flag=new Flags.Flag { name=key };
            flag.isTrue=true;
        }
    }
}
