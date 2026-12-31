#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        sealed class Mask
        {
            public Renderer[] Render;
            public Collider[] Hit;
            public void Set(bool hidden)
            {
                foreach(var r in Render)if(r)r.forceRenderingOff=hidden;
                foreach(var c in Hit)if(c)c.enabled=!hidden;
            }
        }
        sealed class Claim
        {
            public EntityId Id;
            public int Token,Peer;
            public float Until;
            public Item Target;
        }
        static readonly Dictionary<Inventory,Mask> invisible=new Dictionary<Inventory,Mask>();
        static readonly Dictionary<EntityId,Claim> heldDrop=new Dictionary<EntityId,Claim>();
        static readonly DarkwoodEntityScanner ids=new DarkwoodEntityScanner();
        // Keep shared markers until the pickup succeeds and the world is saved again.
        // Leaving early can restore an old drop. Unloading the scene is never a pickup.
        static readonly Dictionary<ulong,int> collectedGifts=new Dictionary<ulong,int>();
        static Claim wanting;
        static Item allowed;
        static void InstallFloor()
        {
            Hook(typeof(DarkwoodRuntimeEntityService),"RegisterAndBroadcastDroppedItem",after:nameof(GiftSpawned));
            Hook(RT,"SubmitDropCommit",rewrite:nameof(DropSnapshot));
            var method=AccessTools.Method(typeof(Item),"getDroppedItem");
            var h=new HarmonyMethod(AccessTools.Method(typeof(Fix),nameof(Pickup))){priority=Priority.First};
            Patcher.Patch(method,prefix:h,postfix:new HarmonyMethod(AccessTools.Method(typeof(Fix),nameof(PickedByHost))));Count++;
            Hook(AccessTools.Inner(RT,"HostCommitHandlers"),"HandlePickupCommit",rewrite:nameof(AfterAcceptedPickup));
            Hook(typeof(SaveManager),"finishSaving",nameof(CommitHostSupplies));
            Hook(typeof(Player),"spawnDroppedInvItem",after:nameof(ClosedRoomGift));
        }
        // Player.spawnDroppedInvItem sends before InvSlot.dropItem clears its source slot.
        // Adjust only the outgoing copy. Dragging may already have emptied or replaced the slot.
        static IEnumerable<CodeInstruction> DropSnapshot(IEnumerable<CodeInstruction> original)
        {
            int hits=0;
            foreach(var op in original)
            {
                yield return op;
                if(!(op.operand is System.Reflection.MethodInfo m) || m.Name!="CaptureLocalPlayerInventory"
                    || m.ReturnType!=typeof(PlayerInventoryStatePayload))continue;
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_2);
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_3);
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,AccessTools.Method(typeof(Fix),nameof(AfterDropSnapshot)));
                hits++;
            }
            if(hits!=1)throw new InvalidProgramException("Cannot locate inventory after dropping an item");
        }
        static PlayerInventoryStatePayload AfterDropSnapshot(PlayerInventoryStatePayload copy,InvItemClass dropped,Player owner)
        {
            if(!owner || owner!=Player.Instance || !Visiting || InvItemClass.isNull(dropped))return copy;
            bool RemoveFrom(Inventory bag,InventorySlotWire[] slots)
            {
                if(!bag || bag.slots==null || slots==null)return false;
                for(int i=0;i<bag.slots.Count && i<slots.Length;i++)
                {
                    if(!ReferenceEquals(bag.slots[i]?.invItem,dropped) || slots[i].Type!=dropped.type)continue;
                    slots[i]=new InventorySlotWire("",0,0,0,false);
                    return true;
                }
                return false;
            }
            if(!RemoveFrom(owner.Inventory,copy.Backpack))RemoveFrom(owner.Hotbar,copy.Hotbar);
            return copy;
        }
        static void SendMap(int peer,EntityId id,ulong k)
        {
            void Row(BinaryWriter w){WriteKey(w,id);w.Write(k);w.Write(sharedFloor.Contains(k));}
            if(peer==0)Broadcast(Op.ObjectKey,Row);
            else Send(peer,Op.ObjectKey,Row);
        }
        // Only player drops use this path. World spawns and monster loot can share the same name.
        static void ClosedRoomGift(Transform __result)
        {
            if(!__result || Hosting || !InHostWorld || !PrepareBook())return;
            var inv=__result.GetComponent<Inventory>();
            if(!inv || Tracked(inv))return;
            var save=inv.GetComponent<SaveableObject>();
            if(save && save.uniqueId==0)save.assignUniqueId();
            ulong key=ids.ToPersistentId(inv).Value;
            mine.MarkShared(key);
            sharedFloor.Add(key);
        }
        static void GiftSpawned(Inventory __0,ulong __result)
        {
            if(!__0 || __result==0 || !Underway || !Hosting || !PrepareBook() || Tracked(__0))return;
            var id=new EntityId(__result,false);
            var save=__0.GetComponent<SaveableObject>();
            if(save && save.uniqueId==0)save.assignUniqueId();
            ulong key=ids.ToPersistentId(__0).Value;
            registry[__0]=id;keyed[id]=key;
            collectedGifts.Remove(key);
            mine.MarkShared(key);
            sharedFloor.Add(key);
            SendMap(0,id,key);
            Log.LogInfo($"[Together] Shared player drop {id}, key {key:X16}");
        }
        static void Catalog()
        {
            var world=World(Game);
            if(world==null)return;
            foreach(var e in world.Entities())
            {
                var inv=e.Value as Inventory;
                if(!inv)continue;
                var id=e.Key;
                registry[inv]=id;
                if(!keyed.TryGetValue(id,out ulong key))
                {
                    if(id.IsPersistent)key=id.Value;
                    else if(!Hosting)continue;
                    else key=ids.ToPersistentId(inv).Value;
                    keyed[id]=key;
                    if(Hosting && !id.IsPersistent)SendMap(0,id,key);
                }
                if(sharedFloor.Contains(key))
                {
                    if(invisible.TryGetValue(inv,out var old)){old.Set(false);invisible.Remove(inv);}
                    continue;
                }
                if(mine.Rows.TryGetValue(key,out var data) && EmptyPickup(data))Conceal(inv);
            }
            foreach(var old in registry.Keys.Where(k=>!k).ToArray())registry.Remove(old);
            foreach(var old in invisible.Keys.Where(k=>!k).ToArray())invisible.Remove(old);
        }
        static bool FindKey(Inventory inv,out ulong key,out EntityId id)
        {
            key=0;
            if(!Hosting && InHostWorld)
            {
                id=ids.ToPersistentId(inv);key=id.Value;
                return key!=0;
            }
            if(!registry.TryGetValue(inv,out id) && !World(Game).TryGetId(inv,out id))
            {
                if(Visiting && (Game.IsLocalDropPending(inv) || inv.TryGetComponent<Item>(out var item) && item.isDroppedItem))return false;
                key=ids.ToPersistentId(inv).Value;
                return key!=0;
            }
            registry[inv]=id;
            if(keyed.TryGetValue(id,out key))return true;
            if(id.IsPersistent)key=id.Value;
            else if(Hosting)key=ids.ToPersistentId(inv).Value;
            else return false;
            keyed[id]=key;
            if(Hosting && !id.IsPersistent)SendMap(0,id,key);
            return key!=0;
        }
        static bool EmptyPickup(byte[] data)
        {
            if(data==null || data.Length<18 || data[0]!=(byte)Source.Floor)return false;
            int count=BitConverter.ToInt32(data,13);
            return count>0 && data.Length==17+count && data[17]==0;
        }
        static void Conceal(Inventory inv)
        {
            if(!inv)return;
            var it=inv.GetComponent<Item>();
            if(!it || !it.isDroppedItem)return;
            if(!invisible.TryGetValue(inv,out var mask))
            {
                mask=new Mask{Render=inv.GetComponentsInChildren<Renderer>(true).Where(r=>r && !r.forceRenderingOff).ToArray(),
                    Hit=inv.GetComponentsInChildren<Collider>(true).Where(c=>c && c.enabled).ToArray()};
                invisible.Add(inv,mask);
            }
            mask.Set(true);
        }
        static bool Pickup(Item __instance, Inventory ___inventory,out ulong __state)
        {
            __state=0;
            if(!__instance || !___inventory || !__instance.isDroppedItem || Tracked(___inventory) || !SuppliesActive)return true;
            if(allowed==__instance)return true;
            if(!ReadyForItems())return false;
            var inv=___inventory;
            try
            {
                if(!FindKey(inv,out ulong key,out var id)){Tip("Item still syncing. Please wait.");return false;}
                if(sharedFloor.Contains(key))
                {
                    if(!Hosting && InHostWorld){__state=key;return true;}
                    bool mayTake=AskShared(__instance,inv,id);
                    if(Hosting && mayTake)__state=key;
                    return mayTake;
                }
                if(invisible.ContainsKey(inv))return false;
                var v=OpenView(inv,Source.Floor,key);
                if(v==null)return false;
                try
                {
                    if(inv.slots.Count==0 || InvItemClass.isNull(inv.slots[0].invItem))
                    {
                        if(mine.Rows.TryGetValue(key,out var old) && EmptyPickup(old))Conceal(inv);
                        return false;
                    }
                    // Use native transfer for stacking, wear, and partial pickups. Hide only an empty supply.
                    bool done=inv.slots[0].transferItemAllToPlayer();
                    if(done || InvItemClass.isNull(inv.slots[0].invItem))
                    {
                        Player.Instance.refreshRecipes();
                        Player.Instance.deselectObject(false);
                        Conceal(inv);
                    }
                }
                finally{CloseView(v);}
                return false;
            }
            catch(Exception e){Warning("Picking up a personal item",e);return false;}
        }
        static void PickedByHost(Inventory ___inventory,ulong __state)
        {
            if(__state==0 || !(Hosting || InHostWorld) || mine==null || !mine.Shared.Contains(__state))return;
            if(___inventory && ___inventory.slots!=null && ___inventory.slots.Count>0 &&
                !InvItemClass.isNull(___inventory.slots[0].invItem))return;
            collectedGifts[__state]=Time.frameCount;
        }
        static IEnumerable<CodeInstruction> AfterAcceptedPickup(IEnumerable<CodeInstruction> source)
        {
            // Rejected pickups get inventory correction and bypass the successful rebuild path.
            int calls=0;
            foreach(var op in source)
            {
                yield return op;
                if(!(op.operand is System.Reflection.MethodInfo m) || m.Name!="RebuildInventoryFromSnapshot")continue;
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_2);
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,AccessTools.Method(typeof(Fix),nameof(PickedByGuest)));
                calls++;
            }
            if(calls!=1)throw new InvalidProgramException("Missing pickup confirmation");
        }
        static void PickedByGuest(PickupCommitMessage msg)
        {
            if(!Hosting || mine==null)return;
            var id=new EntityId(msg.RuntimeEntityId,msg.Persistent);
            if(keyed.TryGetValue(id,out var key) && mine.Shared.Contains(key))
                collectedGifts[key]=Time.frameCount;
            heldDrop.Remove(id);
        }
        static void FinishGiftSave()
        {
            if(!bookOnline || mine==null || collectedGifts.Count==0)return;
            var finished=new HashSet<ulong>();
            foreach(var pair in collectedGifts)
                if(pair.Value!=Time.frameCount)finished.Add(pair.Key);
            if(finished.Count==0)return;
            foreach(var key in finished)
            {
                collectedGifts.Remove(key);
                sharedFloor.Remove(key);
                if(mine.Shared.Remove(key))mine.Dirty=true;
            }
            // Rejoining players only need markers for drops still present in this session.
            foreach(var pair in keyed.ToArray())
                if(finished.Contains(pair.Value))keyed.Remove(pair.Key);
        }
        static bool AskShared(Item it,Inventory inv,EntityId id)
        {
            if(inv.slots.Count==0 || InvItemClass.isNull(inv.slots[0].invItem))return false;
            if(!inv.canTransferItemsToPlayer()){Tip("Make room in your backpack first.");return false;}
            if(Hosting)
            {
                if(heldDrop.TryGetValue(id,out var hold) && Now<hold.Until){Tip("Someone else is picking this up.");return false;}
                return true;
            }
            if(wanting!=null && Now<wanting.Until)return false;
            wanting=new Claim{Id=id,Target=it,Token=++nextId,Until=Now+4};
            Send(0,Op.Reserve,w=>{WriteKey(w,id);w.Write(wanting.Token);});return false;
        }
        static void DropPacket(int peer,Op op,BinaryReader f)
        {
            EntityId id=ReadKey(f);int token=f.ReadInt32();
            if(!Playing || token<=0)return;
            if(peer==0)
            {
                if(op!=Op.Permit || wanting==null || token!=wanting.Token || !wanting.Id.Equals(id))return;
                var q=wanting;wanting=null;
                if(!f.ReadBoolean()){Tip("Another player took this item first.");return;}
                try
                {
                    Item it=q.Target;
                    if(!it || Now>q.Until || (it.transform.position-Player.Instance.transform.position).sqrMagnitude>320*320)return;
                    var inv=it.GetComponent<Inventory>();
                    if(!inv || !inv.canTransferItemsToPlayer() || !FindKey(inv,out var key,out var now) ||
                       !id.Equals(now) || !sharedFloor.Contains(key))return;
                    allowed=it;it.getDroppedItem();
                }
                finally
                {
                    allowed=null;Send(0,Op.Relinquish,w=>{WriteKey(w,id);w.Write(token);});
                }
                return;
            }
            if(op==Op.Relinquish)
            {
                if(heldDrop.TryGetValue(id,out var c) && c.Peer==peer && c.Token==token)heldDrop.Remove(id);
                return;
            }
            if(op!=Op.Reserve || !Hosting)return;
            bool okay=keyed.TryGetValue(id,out var k) && sharedFloor.Contains(k) &&
                (!heldDrop.TryGetValue(id,out var old) || Now>=old.Until) &&
                World(Game).TryGetInventory(id,out var item) && item && item.slots.Count!=0 &&
                !InvItemClass.isNull(item.slots[0].invItem) && Nearby(peer,item.transform.position,360);
            if(okay)heldDrop[id]=new Claim{Id=id,Peer=peer,Token=token,Until=Now+5};
            Send(peer,Op.Permit,w=>{WriteKey(w,id);w.Write(token);w.Write(okay);});
        }
        static void TickDrops()
        {
            if(wanting!=null && Now>wanting.Until){wanting=null;Tip("Pickup not confirmed. Try again.");}
            if(heldDrop.Count!=0)
                foreach(var q in heldDrop.Values.Where(t=>Now>t.Until).ToArray())heldDrop.Remove(q.Id);
        }
        static void DropClaimsFor(int peer)
        {
            foreach(var q in heldDrop.Values.Where(t=>t.Peer==peer).ToArray())heldDrop.Remove(q.Id);
        }
        static void ClearFloor()
        {
            foreach(var m in invisible.Values)m.Set(false);
            invisible.Clear();heldDrop.Clear();collectedGifts.Clear();wanting=null;allowed=null;
        }
    }
}
