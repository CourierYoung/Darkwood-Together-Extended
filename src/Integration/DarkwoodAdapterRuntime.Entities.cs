using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using DarkwoodMultiplayerFramework.Actions;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Entities;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;


namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    public void ReportSharedContainerChanged(Inventory inventory)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||inventory==null||replication.ApplyingRemote)return;
        if(inventory.invType!=Inventory.InvType.itemInv&&inventory.invType!=Inventory.InvType.deathDrop)return;
        if(!replication.TryGetId(inventory,out var id))return;
        try
        {
            var state=replication.CaptureAuthoritativeInventory(id);
            clientSession.Send(ProtocolMessageType.InventoryState,ReplicationProtocolCodec.Encode(state));
            log?.LogInfo($"Sent container id={id.Value:X16} rev={state.Revision} slots={state.Slots.Length}.");
        }
        catch(Exception error){log?.LogWarning($"Failed to report client container mutation for {id}: {error.Message}");}
    }

    private void HandleActionRequest(int peer,ActionRequestMessage request)
    {
        if(request.RequestId==Guid.Empty)return;
        if(request.PlayerId!=peer){RejectAction(peer,request,"PLAYER_ID_MISMATCH",0);return;}
        if(!readyPeers.Contains(peer)){RejectAction(peer,request,"PEER_NOT_READY",0);return;}
        if(actionCache.TryGet(request.RequestId,out var cached))
        {
            if(!cachedActionOwners.TryGetValue(request.RequestId,out var owner)||owner!=peer)
            {
                Queue(peer,ProtocolMessageType.ActionRejected,ReplicationProtocolCodec.Encode(new ActionRejectedMessage(request.RequestId,request.Kind,request.TargetValue,request.TargetPersistent,0,"REQUEST_ID_COLLISION")));
                return;
            }
            duplicateActions++;SendCachedAction(peer,request,cached);return;
        }
        switch(request.Kind)
        {
            case ActionKindWire.Pickup: HandlePickupRequest(peer,request);return;
            case ActionKindWire.Attack: HandleAttackRequest(peer,request);return;
            case ActionKindWire.PadlockUnlock: HandlePadlockUnlock(peer, request); return;
            case ActionKindWire.DoorInteract: HandleDoorInteractRequest(peer,request);return;
            case ActionKindWire.WindowInteract: HandleWindowInteractRequest(peer,request);return;
            case ActionKindWire.ItemActivate: HandleItemActivateRequest(peer,request);return;
            case ActionKindWire.DropItem: HandleDropRequest(peer,request);return;
            case ActionKindWire.ContainerTake: HandleContainerTakeRequest(peer,request);return;
            case ActionKindWire.ContainerPut: HandleContainerPutRequest(peer,request);return;
            case ActionKindWire.ContainerGrab: HandleContainerGrabRequest(peer,request);return;
            case ActionKindWire.HeldToInventory: HandleHeldToInventoryRequest(peer,request);return;
            case ActionKindWire.PlayerGrab: HandlePlayerGrabRequest(peer,request);return;
            case ActionKindWire.HeldToContainer: HandleHeldToContainerRequest(peer,request);return;
            case ActionKindWire.StateObjectInteract: HandleStateObjectInteractRequest(peer,request);return;
            case ActionKindWire.PlayerAction: HandlePlayerActionRequest(peer,request);return;
            case ActionKindWire.ItemInteract: HandleItemInteractRequest(peer,request);return;
            default: RejectAction(peer,request,"UNSUPPORTED_ACTION",0);return;
        }
    }

    private void HandlePickupRequest(int peer,ActionRequestMessage request)
    {
        WarnLegacyAuthorityAction(peer, ActionKindWire.Pickup);
        if (peer > 0) { log?.LogWarning($"[LEGACY-AUTH] peer={peer} sent legacy Pickup. Use a pickup commit."); RejectAction(peer, request, "LEGACY_ACTION_DISABLED", 0); return; }

        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetItem(id,out var item))
        {
            // Check the runtime registry before rejecting a missing binding.
            if (!id.IsPersistent && RuntimeEntities != null) RuntimeEntities.DumpRuntimeCheck(id.Value);
            RejectAction(peer,request,"ENTITY_NOT_FOUND",0);return;
        }
        if(!replication.TryGetState(id,out var state)){RejectAction(peer,request,"ENTITY_STATE_MISSING",0);return;}
        if(!item.gameObject.activeSelf||item.destroyed||!item.isDroppedItem){RejectAction(peer,request,"NOT_PICKABLE",state.Revision);return;}
        var droppedInventory=DarkwoodDroppedItemAccessor.GetInventory(item);
        if(droppedInventory==null||droppedInventory.slots==null||droppedInventory.slots.Count==0||InvItemClass.isNull(droppedInventory.slots[0].invItem)){RejectAction(peer,request,"ITEM_EMPTY",state.Revision);return;}
        if(!Players.TryGetInventory(peer,out var shadow)){RejectAction(peer,request,"PLAYER_INVENTORY_MISSING",state.Revision);return;}
        var source=droppedInventory.slots[0].invItem;
        // Collect ground drops directly into inventory.
        PickupPayload pp;
        try { pp = ReplicationProtocolCodec.DecodePickup(request.Payload); } catch (Exception) { pp = default; }
        if (!InvItemClass.isNull(source) && !string.IsNullOrEmpty(pp.ItemType) && (pp.ItemType != source.type || pp.Amount != source.amount))
        { RejectAction(peer, request, "PICKUP_MISMATCH", state.Revision); return; }
        if (Players.TryGetRemotePosition(peer, out var rpos) && item.transform != null)
        {
            try { if (Vector3.Distance(rpos, item.transform.position) > 4f) { RejectAction(peer, request, "TOO_FAR", state.Revision); return; } } catch (Exception) { }
        }
        if (!shadow.CanFit(source)) { RejectAction(peer, request, "INVENTORY_FULL", state.Revision); return; }
        if (!shadow.AddItem(source)) { RejectAction(peer, request, "INVENTORY_FULL", state.Revision); return; } // A successful update increments the revision.
        ActionResultMessage result = default;
        var invState = shadow.CaptureState(peer); // Include the inventory revision.
        if (!id.IsPersistent && RuntimeEntities != null)
        {
            droppedInventory.slots[0].removeItem();
            droppedInventory.refreshItems();
            ulong rev=0; if (replication.TryGetState(id, out var st)) rev = st.Revision;
            // Acknowledge the new inventory before sending the despawn.
            result=new ActionResultMessage(request.RequestId,request.Kind,id.Value,id.IsPersistent,rev+1,ReplicationProtocolCodec.Encode(invState));
            RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(rev+1),string.Empty)));acceptedActions++;
            cachedActionResults[request.RequestId]=result;
            cachedActionOwners[request.RequestId]=peer;
            Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result)); // Acknowledge first.
            serverTick++;
            RuntimeEntities.BroadcastDespawn(id.Value, RuntimeEntityDespawnReason.Collected); // Despawn second.
            replication.UnregisterRuntimeEntity(id);
            if (item != null) try { UnityEngine.Object.Destroy(item.gameObject); } catch (Exception) { }
            log?.LogInfo($"[RUNTIME] pickup id={id} peer={peer} {source.type} x{source.amount} moved to inventory rev={invState.Revision}. Despawned runtime entity.");
            return;
        }
        droppedInventory.slots[0].removeItem();
        droppedInventory.refreshItems();
        var despawn=replication.MarkDespawned(id);serverTick++;
        result=new ActionResultMessage(request.RequestId,request.Kind,id.Value,id.IsPersistent,despawn.Revision,ReplicationProtocolCodec.Encode(invState));
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(despawn.Revision),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result;
        cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result));
        var delta=ReplicationProtocolCodec.Encode(new EntityDeltaMessage(CurrentScene,serverTick,Array.Empty<EntityStateWire>(),new[]{despawn}));
        JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.EntityDelta, delta);
        foreach(var readyPeer in readyPeers.ToArray())Queue(readyPeer,ProtocolMessageType.EntityDelta,delta);
        log?.LogInfo($"[RUNTIME] pickup id={id} peer={peer} {source.type} x{source.amount} moved to inventory rev={invState.Revision}. Removed persistent item.");
    }

    private void HandleItemInteractRequest(int peer,ActionRequestMessage request)
    {
        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetItem(id,out var item)){RejectAction(peer,request,"ITEM_NOT_FOUND",0);return;}
        var interact=ReplicationProtocolCodec.DecodeInteract(request.Payload);
        item.searched = interact.ValueA != 0;
        AcceptInteract(peer,request,id,item,0);
        log?.LogInfo($"Host applied interaction {request.RequestId} player={peer} item={id} searched={item.searched}.");
    }

    private void HandleContainerTakeRequest(int peer,ActionRequestMessage request)
    {
        ContainerTakePayload payload;
        try{payload=ReplicationProtocolCodec.DecodeContainerTake(request.Payload);}
        catch(Exception error){RejectAction(peer,request,"INVALID_TAKE_PAYLOAD",0);log?.LogWarning($"ContainerTake payload rejected from peer {peer}: {error.Message}");return;}
        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetInventory(id,out var container)){RejectAction(peer,request,"CONTAINER_NOT_FOUND",0);return;}
        if(!DarkwoodEntityStateAdapter.IsShared(container)){RejectAction(peer,request,"NOT_SHARED_CONTAINER",0);return;}
        if(payload.SlotIndex<0||payload.SlotIndex>=container.slots.Count){RejectAction(peer,request,"SLOT_OUT_OF_RANGE",0);return;}
        var slot=container.slots[payload.SlotIndex];
        if(InvItemClass.isNull(slot.invItem)){RejectAction(peer,request,"SLOT_EMPTY",0);return;}
        var amount=Math.Min(payload.Amount,slot.invItem.amount);
        if(amount<=0){RejectAction(peer,request,"INVALID_AMOUNT",0);return;}
        if(!Players.TryGetInventory(peer,out var shadow)){RejectAction(peer,request,"PLAYER_INVENTORY_MISSING",0);return;}
        var item=new InvItemClass(slot.invItem);
        item.amount=amount; // Copy only the requested quantity to avoid duplicating the stack.
        if(!shadow.CanAdd(item)){RejectAction(peer,request,"INVENTORY_FULL",0);return;}
        // Move items from the container to the inventory mirror.
        slot.invItem.amount-=amount;
        if(slot.invItem.amount<=0)slot.removeItem();
        slot.inventory?.refreshItems();
        shadow.Add(item);
        // Send the resulting contents to all clients immediately.
        var state=replication.CaptureAuthoritativeInventory(id);
        BroadcastInventory(state);
        var result=new ActionResultMessage(request.RequestId,request.Kind,id.Value,id.IsPersistent,state.Revision,ReplicationProtocolCodec.Encode(shadow.CaptureState(peer)));
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(state.Revision),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result;cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result));
        log?.LogInfo($"ContainerTake accepted {request.RequestId}: peer {peer}, {item.type} x{amount}, container {id}, slot {payload.SlotIndex}.");
    }

    // Move a shared container stack onto the player's cursor.
    private void HandleContainerGrabRequest(int peer,ActionRequestMessage request)
    {
        WarnLegacyAuthorityAction(peer, ActionKindWire.ContainerGrab);
        if (peer > 0) { log?.LogWarning($"[LEGACY-AUTH] peer={peer} sent legacy ContainerGrab. Submit an inventory transaction."); RejectAction(peer, request, "LEGACY_ACTION_DISABLED", 0); return; }

        ContainerGrabPayload payload;
        try{payload=ReplicationProtocolCodec.DecodeContainerGrab(request.Payload);}
        catch(Exception error){RejectAction(peer,request,"INVALID_GRAB_PAYLOAD",0);log?.LogWarning($"ContainerGrab payload rejected from peer {peer}: {error.Message}");return;}
        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetInventory(id,out var container)){RejectAction(peer,request,"CONTAINER_NOT_FOUND",0);return;}
        if(!DarkwoodEntityStateAdapter.IsShared(container)){RejectAction(peer,request,"NOT_SHARED_CONTAINER",0);return;}
        if(payload.SlotIndex<0||payload.SlotIndex>=container.slots.Count){RejectAction(peer,request,"SLOT_OUT_OF_RANGE",0);return;}
        var slot = container.slots[payload.SlotIndex];
        if (InvItemClass.isNull(slot.invItem)) { RejectAction(peer, request, "SLOT_EMPTY", 0); return; }
        // Use the complete stack from the authoritative slot.
        var amount = Math.Max(1, slot.invItem.amount);
        // Reject the grab if it would overwrite another held item.
        if(HeldItems.ContainsKey(peer)){RejectAction(peer,request,"ALREADY_HOLDING",0);return;}
        // Move the container contents to the cursor.
        var held=new HeldItemStatePayload(slot.invItem.type,amount,slot.invItem.durability,(int)slot.invItem.modifierQuality,slot.invItem.isRecipe,DarkwoodInventoryAdapter.Equipment(slot.invItem));
        slot.invItem.amount-=amount;
        if(slot.invItem.amount<=0)slot.removeItem();
        slot.inventory?.refreshItems();
        HeldItems[peer]=held;
        var state=replication.CaptureAuthoritativeInventory(id);
        // Deliver the action result before clearing the client's source slot so native replay can read it.
        var result=new ActionResultMessage(request.RequestId,request.Kind,id.Value,id.IsPersistent,state.Revision,ReplicationProtocolCodec.Encode(held));
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(state.Revision),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result;cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result)); // Queue the acknowledgement first.
        BroadcastInventory(state); // Reconcile the container on all clients, including the sender.
        log?.LogInfo($"[RUNTIME] ContainerGrab accepted {request.RequestId}: peer {peer} took {held.Type} x{held.Amount} onto the cursor from container {id} slot {payload.SlotIndex}.");
    }

    // Place the held item in the requested player slot.
    private void HandleHeldToInventoryRequest(int peer,ActionRequestMessage request)
    {
        WarnLegacyAuthorityAction(peer, ActionKindWire.HeldToInventory);
        if (peer > 0) { log?.LogWarning($"[LEGACY-AUTH] peer={peer} sent legacy HeldToInventory. Submit an inventory transaction."); RejectAction(peer, request, "LEGACY_ACTION_DISABLED", 0); return; }

        HeldToInventoryPayload payload;
        try{payload=ReplicationProtocolCodec.DecodeHeldToInventory(request.Payload);}
        catch(Exception error){RejectAction(peer,request,"INVALID_HELD_PLACE_PAYLOAD",0);log?.LogWarning($"HeldToInventory payload rejected from peer {peer}: {error.Message}");return;}
        if(!HeldItems.TryGetValue(peer,out var held)||held.IsEmpty){RejectAction(peer,request,"NOT_HOLDING",0);return;}
        if(!Players.TryGetInventory(peer,out var shadow)){RejectAction(peer,request,"PLAYER_INVENTORY_MISSING",0);return;}
        // Wait for actual inventory capacity before handling the first item transfer.
        if(!shadow.TopologyReady){RejectAction(peer,request,"PLAYER_INVENTORY_NOT_READY",0);return;}
        // Log the destination and reported capacity for placement failures.
        log?.LogInfo($"[HELD] place-validate peer={peer} target={(payload.FromHotbar?"hotbar":"playerInv")}:{payload.TargetSlot} backpackCount={shadow.BackpackCountOut} hotbarCount={shadow.HotbarCountOut} backpackCapacity={shadow.BackpackCapacity} hotbarCapacity={shadow.HotbarCapacity} heldType={held.Type} heldAmount={held.Amount}");
        var item=DarkwoodInventoryAdapter.Restore(held.Type,held.Durability,held.Amount,(InvItem.ModifierQuality)held.Quality,held.Recipe,held.Equipment);
        var place=shadow.PlaceAt(payload.FromHotbar,payload.TargetSlot,item);
        if(place!=DarkwoodPlayerInventoryShadow.HeldPlaceResult.Placed&&place!=DarkwoodPlayerInventoryShadow.HeldPlaceResult.Stacked)
        { RejectAction(peer,request,place==DarkwoodPlayerInventoryShadow.HeldPlaceResult.Occupied?"SLOT_OCCUPIED":"INVALID_TARGET_SLOT",0);
          log?.LogInfo($"[HELD] place-rejected peer={peer} {held.Type} x{held.Amount} destination={(payload.FromHotbar?"hotbar":"playerInv")}:{payload.TargetSlot} result={place}."); return; }
        HeldItems.Remove(peer);
        var result=new ActionResultMessage(request.RequestId,request.Kind,0,false,0,ReplicationProtocolCodec.Encode(shadow.CaptureState(peer)));
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(0),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result;cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result));
        log?.LogInfo($"[HELD] place-accepted peer={peer} {held.Type} x{held.Amount} destination={(payload.FromHotbar?"hotbar":"playerInv")}:{payload.TargetSlot} result={place}.");
    }

    // Execute the native interaction on the host and broadcast the resulting state.
    public void BroadcastStateNow(EntityId id)
    {
        if (!Session.IsHost) return;
        var wire = replication.CaptureNow(id);
        if (wire == null) return;
        var delta = ReplicationProtocolCodec.Encode(new EntityDeltaMessage(CurrentScene, serverTick, new[] { wire.Value }, Array.Empty<EntityStateWire>()));
        JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.EntityDelta, delta);
        foreach (var rp in readyPeers.ToArray()) Queue(rp, ProtocolMessageType.EntityDelta, delta);
        log?.LogInfo($"[STATE] Immediate state update entity={id.Value:X8} schema={wire.Value.StateSchema} rev={wire.Value.Revision} source=Host");
    }

    private void HandleStateObjectInteractRequest(int peer, ActionRequestMessage request)
    {
        StateObjectIntentPayload payload;
        try { payload = ReplicationProtocolCodec.DecodeStateObjectIntent(request.Payload); }
        catch (Exception error) { RejectAction(peer, request, "INVALID_STATE_INTENT", 0); log?.LogWarning($"StateObjectInteract payload rejected from peer {peer}: {error.Message}"); return; }
        var id = new EntityId(request.TargetValue, request.TargetPersistent);
        if (!replication.TryGetBinding(id, out var binding) || binding.Primary == null) { RejectAction(peer, request, "ENTITY_NOT_FOUND", 0); return; }
        var comp = binding.Primary;
        // Generators bind through an item owner. Resolve the generator component on that owner.
        var generator = comp.GetComponent<Generator>() ?? comp.GetComponentInChildren<Generator>(true);
        // Dispatch to the component type on the host.
        if (payload.Interaction.StartsWith("build/", StringComparison.Ordinal))
        {
            if (!byte.TryParse(payload.Interaction.Substring(6), out var option) || !ConstructAction.Apply(comp, option))
            { RejectAction(peer, request, "INVALID_BUILD", 0); return; }
            BroadcastAction(id, DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions.ActionSyncManager.Keys.Construct, option, peer);
            BroadcastStateNow(id);
        }
        else if (generator != null && payload.Interaction == "fuel")
        {
            if (generator.fuel < generator.maxFuel) generator.addFuel(1f);
            BroadcastStateNow(id);
        }
        else if (generator != null)
        {
            var g = generator;
            // Compare host state before and after interaction with the broadcast revision.
            var hostBefore = g.isOn;
            if (!g.isOn && g.fuel <= 0f && (payload.Interaction == "toggle" || payload.Interaction == "on"))
            { BroadcastStateNow(id); RejectAction(peer, request, "GENERATOR_EMPTY", 0); return; }
            if (payload.Interaction == "toggle") { if (g.isOn) g.turnOff(); else g.turnOn(); }
            else if (payload.Interaction == "on") { if (!g.isOn) g.turnOn(); }
            else if (payload.Interaction == "off") { if (g.isOn) g.turnOff(); }
            else { RejectAction(peer, request, "UNKNOWN_INTERACTION", 0); return; }
            var hostAfter = g.isOn;
            var broadcastRev = replication.AllocateRevision();
            log?.LogInfo($"[WORLD-INTERACT] id=0x{id.Value:X8} peer={peer} interaction={payload.Interaction} localBefore={hostBefore} requested={payload.Interaction} hostBefore={hostBefore} hostAfter={hostAfter} broadcastRevision={broadcastRev}");
            log?.LogInfo($"[GENERATOR] id={id.Value:X8} peer={peer} interaction={payload.Interaction} running={g.isOn} fuel={g.fuel:F0} after native power change");
            BroadcastStateNow(id);
            // Send changes to every powered item immediately so lights follow the generator.
            try
            {
                var powered = 0;
                foreach (var pitem in g.powerItems)
                {
                    if (pitem == null) continue;
                    if (replication.TryGetId(pitem, out var lampId))
                    {
                        var lampLight = false;
                        try { var il = pitem.GetComponentInChildren<ItemLight>(true); lampLight = il != null && il.light != null && il.light.enabled; } catch (Exception) { }
                        log?.LogInfo($"[GEN-LAMP] {pitem.name} hasPower={pitem.hasPower} isOn={pitem.isOn} lightEnabled={lampLight}");
                        BroadcastStateNow(lampId); powered++;
                    }
                }
                if (powered > 0) log?.LogInfo($"[GENERATOR] Sent {powered} powered item updates for generator id={id.Value:X8}.");
            }
            catch (Exception error) { log?.LogWarning($"[GENERATOR] Failed to broadcast powered items: {error.Message}"); }
            BroadcastAction(id, DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions.ActionSyncManager.Keys.GeneratorToggle, (byte)(g.isOn ? 1 : 0), peer);
        }
        else
        {
            RejectAction(peer, request, "NOT_STATE_OBJECT", 0);
            log?.LogWarning($"[STATE] peer={peer} requested unsupported state interaction on entity {id.Value:X8} ({comp.GetType().Name}).");
            return;
        }
        var ack = new ActionResultMessage(request.RequestId, request.Kind, request.TargetValue, request.TargetPersistent, 0, Array.Empty<byte>());
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId, true, new StateVersion(0), string.Empty))); acceptedActions++;
        cachedActionResults[request.RequestId] = ack; cachedActionOwners[request.RequestId] = peer;
        Queue(peer, ProtocolMessageType.ActionResult, ReplicationProtocolCodec.Encode(ack));
    }

    // Service entry points.
    public void PlayerSyncSendPose() => SendLocalPose();
    /// <summary>Look up a bound shared container by ID.</summary>
    public bool TryGetBoundInventory(EntityId id, out Inventory inventory) => replication.TryGetInventory(id, out inventory!);
    /// <summary>Check whether the complete join snapshot has arrived.</summary>
    public bool SnapshotTransferComplete => bindingAssembler != null && bindingAssembler.IsComplete;

    // Relay player actions already performed locally.
    public bool TryRequestPlayerAction(string action)
    {
        if (clientSession?.Session.Lifecycle.State != ConnectionState.Ready || string.IsNullOrEmpty(action)) return false;
        var payload = ReplicationProtocolCodec.Encode(new PlayerActionPayload(action));
        var request = new ActionRequestMessage(Guid.NewGuid(), clientSession.PeerId, ActionKindWire.PlayerAction, 0, false, 0, payload);
        pendingActions[request.RequestId] = request;
        clientSession.Send(ProtocolMessageType.ActionRequest, ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"[EVENT] Sent completed player action {action} for host relay.");
        return true;
    }
    public void RelayPlayerAction(int sourcePeer, PlayerActionPayload payload)
    {
        var bytes = ReplicationProtocolCodec.Encode(payload);
        foreach (var rp in readyPeers.ToArray())
            if (rp != sourcePeer) Queue(rp, ProtocolMessageType.PlayerAction, bytes);
        log?.LogInfo($"[EVENT] playerAction relay: {payload.Action} from={sourcePeer} → others");
    }

    private void HandlePlayerActionRequest(int peer, ActionRequestMessage request)
    {
        PlayerActionPayload payload;
        try { payload = ReplicationProtocolCodec.DecodePlayerAction(request.Payload); } catch (Exception) { payload = default; }
        // Forward the action without executing it a second time.
        RelayPlayerAction(peer, payload);
        var ack = new ActionResultMessage(request.RequestId, request.Kind, request.TargetValue, request.TargetPersistent, 0, Array.Empty<byte>());
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId, true, new StateVersion(0), string.Empty))); acceptedActions++;
        cachedActionResults[request.RequestId] = ack; cachedActionOwners[request.RequestId] = peer;
        Queue(peer, ProtocolMessageType.ActionResult, ReplicationProtocolCodec.Encode(ack));
    }

    // Reuse the guest's native drop as its network proxy.
    public Inventory? PendingLocalDropInventory;
    public string PendingLocalDropType = "";
    public int PendingLocalDropAmount;
    public Vector3 PendingLocalDropPos;
    public float PendingLocalDropAt;
    public void SetPendingLocalDrop(Inventory? inv, string type, int amount, Vector3 pos)
    { PendingLocalDropInventory = inv; PendingLocalDropType = type ?? ""; PendingLocalDropAmount = amount; PendingLocalDropPos = pos; PendingLocalDropAt = Time.unscaledTime; }
    private void ClearPendingLocalDrop() { PendingLocalDropInventory = null; PendingLocalDropType = ""; PendingLocalDropAmount = 0; }
    public Inventory? TakePendingLocalDrop(RuntimeEntitySpawnMessage spawn)
    {
        var inv = PendingLocalDropInventory;
        if (inv == null || inv.gameObject == null) { ClearPendingLocalDrop(); return null; }
        var s0 = (inv.slots != null && inv.slots.Count > 0) ? inv.slots[0].invItem : null;
        if (s0 == null || InvItemClass.isNull(s0) || s0.type != PendingLocalDropType) { ClearPendingLocalDrop(); return null; }
        var spawnPos = new Vector3(spawn.X, spawn.Y, spawn.Z);
        if (Vector3.Distance(PendingLocalDropPos, spawnPos) > 3f) { ClearPendingLocalDrop(); return null; }
        ClearPendingLocalDrop();
        return inv;
    }
    // Assign a token to the completed local drop.
    public ulong NextLocalDropToken = 1;
    public void SubmitDropCommit(Inventory captured, InvItemClass item, Player player)
    {
        if (captured == null || item == null || player == null) return;
        if (clientSession == null || clientSession.Session.Lifecycle.State != ConnectionState.Ready) return;
        var slot0 = (captured.slots != null && captured.slots.Count > 0) ? captured.slots[0].invItem : null;
        if (slot0 == null || InvItemClass.isNull(slot0)) return;
        var token = NextLocalDropToken++;
        var pos = captured.transform.position;
        var rot = captured.transform.rotation;
        var selfPeer = clientSession?.PeerId ?? 0;
        var rev = NextLocalInventoryRevision(selfPeer);
        try
        {
            var st = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
            var commit = new DropCommitMessage(
                System.Guid.NewGuid(),
                token, slot0.type ?? string.Empty, slot0.amount, slot0.durability,
                (int)slot0.modifierQuality, slot0.isRecipe,
                pos.x, pos.y, pos.z, rot.x, rot.y, rot.z, rot.w,
                selfPeer,
                rev,
                st.Backpack, st.Hotbar, DarkwoodInventoryAdapter.Equipment(slot0));
            clientSession.Send(ProtocolMessageType.DropCommit, ReplicationProtocolCodec.Encode(commit));
        }
        catch (Exception)
        {
            // Send the commit without a backpack snapshot if capture fails.
            var commit = new DropCommitMessage(
                System.Guid.NewGuid(), token, slot0.type ?? string.Empty, slot0.amount, slot0.durability,
                (int)slot0.modifierQuality, slot0.isRecipe,
                pos.x, pos.y, pos.z, rot.x, rot.y, rot.z, rot.w,
                selfPeer, rev,
                Array.Empty<InventorySlotWire>(), Array.Empty<InventorySlotWire>(), DarkwoodInventoryAdapter.Equipment(slot0));
            clientSession.Send(ProtocolMessageType.DropCommit, ReplicationProtocolCodec.Encode(commit));
        }
        // Keep the native drop until the host returns its token.
        SetPendingLocalDropEx(captured, slot0.type, slot0.amount, pos, token);
        log?.LogInfo($"[DROP] Sent DropCommit token=0x{token:X8} type={slot0.type} x{slot0.amount}. Waiting for the host spawn.");
    }
    private readonly Dictionary<ulong, Inventory> pendingLocalDropByToken = new Dictionary<ulong, Inventory>();
    private readonly Dictionary<ulong, string> pendingLocalDropType = new Dictionary<ulong, string>();
    private readonly Dictionary<ulong, int> pendingLocalDropAmount = new Dictionary<ulong, int>();
    private readonly Dictionary<ulong, Vector3> pendingLocalDropPos = new Dictionary<ulong, Vector3>();
    private void SetPendingLocalDropEx(Inventory inv, string type, int amount, Vector3 pos, ulong token)
    {
        if (inv == null) { pendingLocalDropByToken.Remove(token); pendingLocalDropType.Remove(token); pendingLocalDropAmount.Remove(token); pendingLocalDropPos.Remove(token); return; }
        pendingLocalDropByToken[token] = inv; pendingLocalDropType[token] = type ?? ""; pendingLocalDropAmount[token] = amount; pendingLocalDropPos[token] = pos;
    }
    public Inventory? TakePendingLocalDropByToken(ulong token, string? expectedType)
    {
        if (!pendingLocalDropByToken.TryGetValue(token, out var inv) || inv == null || inv.gameObject == null) { DropPendingByToken(token); return null; }
        var s0 = (inv.slots != null && inv.slots.Count > 0) ? inv.slots[0].invItem : null;
        if (!pendingLocalDropType.TryGetValue(token, out var recordedType) ||
            !pendingLocalDropAmount.TryGetValue(token, out var recordedAmount) ||
            s0 == null || InvItemClass.isNull(s0) || s0.type != recordedType || s0.amount != recordedAmount ||
            (expectedType != null && expectedType != recordedType)) { DropPendingByToken(token); return null; }
        DropPendingByToken(token);
        return inv;
    }
    private void DropPendingByToken(ulong token)
    {
        pendingLocalDropByToken.Remove(token); pendingLocalDropType.Remove(token); pendingLocalDropAmount.Remove(token); pendingLocalDropPos.Remove(token);
    }
    // Identify local drops reserved for their own spawn reply.
    public bool IsLocalDropPending(Inventory inv)
    {
        if (inv == null) return false;
        if (PendingLocalDropInventory != null && ReferenceEquals(PendingLocalDropInventory, inv)) return true;
        lock (pendingLocalDropByToken)
        {
            foreach (var kv in pendingLocalDropByToken) if (kv.Value != null && ReferenceEquals(kv.Value, inv)) return true;
        }
        return false;
    }
    public void TickPendingLocalDrop()
    {
        // Support older pending entries without tokens.
        if (PendingLocalDropInventory != null && Time.unscaledTime - PendingLocalDropAt > 2.5f)
        {
            log?.LogInfo("[TRUST] Removed the unconfirmed local drop to prevent a duplicate.");
            try { UnityEngine.Object.Destroy(PendingLocalDropInventory.gameObject); } catch (Exception) { }
            ClearPendingLocalDrop();
        }
        if (pendingLocalDropByToken.Count == 0) return;
        // Keep tokens until spawn or registration during world stabilization.
    }

    // Retry capture on later frames if the native drop is not ready immediately.
    private readonly List<(InvItemClass Item, Player Player, float Until)> pendingDropCaptures = new List<(InvItemClass, Player, float)>();
    internal void QueuePendingDropCapture(InvItemClass item, Player player)
    {
        if (InvItemClass.isNull(item) || player == null) return;
        pendingDropCaptures.Add((item, player, Time.unscaledTime + 1.0f));
    }
    internal void TickPendingDropCaptureRetry()
    {
        if (pendingDropCaptures.Count == 0) return;
        var now = Time.unscaledTime;
        var retry = new List<(InvItemClass Item, Player Player, float Until)>(pendingDropCaptures);
        pendingDropCaptures.Clear();
        foreach (var p in retry)
        {
            var ok = false;
            try
            {
                if (p.Player != null && p.Player.gameObject != null && now < p.Until && DarkwoodDropPatch.TryCaptureSpawnedDropped(p.Item, p.Player, out var captured))
                {
                    SubmitDropCommit(captured, p.Item, p.Player);
                    log?.LogInfo($"[DROP] Drop capture retry succeeded. Sent DropCommit ({p.Item.type}).");
                    ok = true;
                }
            }
            catch (Exception) { }
            if (!ok && now < p.Until) pendingDropCaptures.Add(p); // Try again next frame.
        }
    }

    // Request host removal when dismantling a persistent object locally.
    internal void HandleRemoveWorldItemRequest(int peer, Core.EntityId id)
    {
        if (!replication.TryGetComponent(id, out var component) || component == null || component.gameObject == null)
        { log?.LogWarning($"[A3-REMOVE] peer={peer} requested removal of missing entity id={id}"); return; }
        if (!id.IsPersistent || !(component is Item || (component is Inventory inv && DarkwoodEntityStateAdapter.IsShared(inv))))
        { log?.LogWarning($"[A3-REMOVE] denied non-item id={id}"); return; }
        log?.LogInfo($"[A3-REMOVE] peer={peer} removed persistent object id={id} name={component.name}. Host will broadcast despawn.");
        try { UnityEngine.Object.Destroy(component.gameObject); }
        catch (Exception error) { log?.LogWarning($"[A3-REMOVE] Host removal failed id={id}: {error.Message}"); }
    }
    internal void ReportLocalRemoval(Core.EntityId id)
    {
        if (clientSession == null || clientSession.Session.Lifecycle.State != ConnectionState.Ready) return;
        try
        {
            clientSession.Send(ProtocolMessageType.RemoveWorldItem, ReplicationProtocolCodec.Encode(new RemoveWorldItemMessage(id.Value, id.IsPersistent)));
            log?.LogInfo($"[A3-REMOVE] Reported local removal of persistent entity id={id}");
        }
        catch (Exception error) { log?.LogWarning($"[A3-REMOVE] Failed to report id={id}: {error.Message}"); }
    }

    // Detect destroyed persistent bindings using Unity object lifetime.
    private float nextRemovalScan;
    private readonly HashSet<long> reportedRemoval = new HashSet<long>();
    internal void TickRemovalReporter()
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != ConnectionState.Ready) return;
        if (Time.unscaledTime < nextRemovalScan) return;
        nextRemovalScan = Time.unscaledTime + 1f;
        foreach (var pair in replication.EntitySnapshot())
        {
            if (!pair.Key.IsPersistent) continue;
            var gone = false;
            try { gone = pair.Value == null || pair.Value.gameObject == null; } catch { gone = true; }
            if (!gone) continue;
            var key = unchecked((long)pair.Key.Value);
            if (reportedRemoval.Contains(key)) continue;
            if (reportedRemoval.Count > 512) reportedRemoval.Clear();
            reportedRemoval.Add(key);
            ReportLocalRemoval(pair.Key);
        }
    }

    // Traps close on the player's machine. Relay that transition through the host.
    private readonly Dictionary<Item, bool> trapWatch = new Dictionary<Item, bool>();
    private float nextTrapWatchScan;
    private float nextTrapDiscover;
    public void WatchTrap(Item item)
    {
        if (!IsClient || item == null || item.gameObject == null) return;
        try { trapWatch[item] = ResolveTrapTrigger(item)?.triggered ?? false; } catch (Exception) { }
    }
    private Trigger ResolveTrapTrigger(Item item)
    {
        try { return item.GetComponent<Trigger>() ?? item.GetComponentInChildren<Trigger>(true); }
        catch (Exception) { return null; }
    }
    internal void TickTrapWatch()
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != ConnectionState.Ready) return;
        if (Time.unscaledTime < nextTrapWatchScan) return;
        nextTrapWatchScan = Time.unscaledTime + 0.4f;
        if (trapWatch.Count == 0)
        {
            // Scan occasionally for traps whose state has never changed on the host.
            if (Time.unscaledTime < nextTrapDiscover) return;
            nextTrapDiscover = Time.unscaledTime + 3f;
            try
            {
                foreach (var it in UnityEngine.Object.FindObjectsOfType<Item>(true))
                {
                    if (it == null || it.gameObject == null || trapWatch.Count > 256) break;
                    if (!DarkwoodMultiplayerFramework.DarkwoodAdapter.World.BearTrapStateAdapter.IsBearTrap(it)) continue;
                    if (!replication.TryGetId(it, out _)) continue;
                    WatchTrap(it);
                }
            }
            catch (Exception) { }
            return;
        }
        foreach (var kv in trapWatch.ToArray())
        {
            var item = kv.Key;
            if (item == null || item.gameObject == null) { trapWatch.Remove(kv.Key); continue; }
            var now = false;
            try { var t = ResolveTrapTrigger(item); now = t != null && t.triggered; } catch (Exception) { }
            if (now && !kv.Value)
            {
                trapWatch[kv.Key] = true;
                if (replication.TryGetId(item, out var id)) ReportTrapTriggeredLocally(item, id);
            }
        }
    }
    /// <summary>Notify the host when a local trap closes.</summary>
    public void ReportTrapTriggeredLocally(Item item, Core.EntityId id)
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != ConnectionState.Ready || replication.ApplyingRemote) return;
        try
        {
            clientSession.Send(ProtocolMessageType.TrapTriggered, ReplicationProtocolCodec.Encode(new TrapTriggeredMessage(id.Value, id.IsPersistent)));
            DarkwoodAdapterRuntime.LogMessage($"[TRAP-REPORT] Reported local trap activation item={item.name} id={id.Value:X8} persistent={id.IsPersistent}");
        }
        catch (Exception error) { log?.LogWarning($"[TRAP-REPORT] Report failed: {error.Message}"); }
    }
    /// <summary>Close the host trap if necessary and send the resulting state immediately.</summary>
    internal void HandleTrapTriggeredRequest(int peer, Core.EntityId id)
    {
        if (!Session.IsHost || quitting) return;
        if (!replication.TryGetBinding(id, out var binding) || binding.Item == null || binding.Item.gameObject == null)
        {
            log?.LogWarning($"[TRAP-REPORT] Ignored trap report from peer={peer} for missing entity id={id}.");
            return;
        }
        var item = binding.Item;
        if (!DarkwoodMultiplayerFramework.DarkwoodAdapter.World.BearTrapStateAdapter.IsBearTrap(item)) { log?.LogWarning($"[TRAP-REPORT] Ignored trap report from peer={peer} for non-trap object name={item.name}."); return; }
        try
        {
            var t = ResolveTrapTrigger(item);
            if (t != null && !t.triggered)
            {
                DarkwoodAdapterRuntime.LogMessage($"[TRAP-REPORT] Host closed the reported trap item={item.name} id={id.Value:X8}");
                t.switchToTriggered(); // Close the original to prevent a second activation.
            }
            else
            {
                DarkwoodAdapterRuntime.LogMessage($"[TRAP-REPORT] Trap already closed or missing trigger item={item.name} id={id.Value:X8}");
            }
        }
        catch (Exception error) { log?.LogWarning($"[TRAP-REPORT] Host failed to close trap: {error.Message}"); }
        BroadcastStateNow(id); // Clients replay the transition only once.
    }

    // Publish a completed host action for replay.
    private void BroadcastAction(Core.EntityId id, byte actionKey, byte param0, int actorId)
    {
        try { Actions?.BroadcastExecuted(this, id, actionKey, new[] { param0 }, actorId); }
        catch (Exception error) { log?.LogWarning($"[ACTION] Broadcast failed key={actionKey} id={id} error={error.Message}"); }
    }

    // Send power changes after a host player operates the generator.
    public void BroadcastHostGeneratorToggle(Component primaryItem, Generator generator)
    {
        if (!Session.IsHost || quitting || primaryItem == null || generator == null) return;
        if (!replication.TryGetId(primaryItem, out var id))
        {
            log?.LogInfo("[GEN-LOCAL] Generator has no entity ID. Waiting for the periodic state update.");
            return;
        }
        log?.LogInfo($"[GEN-LOCAL] Host activated generator id={id.Value:X8} name={primaryItem.name} running={generator.isOn}. Broadcasting now.");
        BroadcastAction(id, DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions.ActionSyncManager.Keys.GeneratorToggle, (byte)(generator.isOn ? 1 : 0), 0);
        try
        {
            var powered = 0;
            foreach (var pitem in generator.powerItems)
            {
                if (pitem == null) continue;
                if (replication.TryGetId(pitem, out var lampId))
                {
                    var lampLight = false;
                    try { var il = pitem.GetComponentInChildren<ItemLight>(true); lampLight = il != null && il.light != null && il.light.enabled; } catch (Exception) { }
                    log?.LogInfo($"[GEN-LAMP] {pitem.name} hasPower={pitem.hasPower} isOn={pitem.isOn} lightEnabled={lampLight}");
                    BroadcastStateNow(lampId); powered++;
                }
            }
            if (powered > 0) log?.LogInfo($"[GENERATOR] Host sent {powered} powered item updates for generator id={id.Value:X8}.");
        }
        catch (Exception error) { log?.LogWarning($"[GENERATOR] Failed to broadcast powered items: {error.Message}"); }
    }

    // The client maintains increasing inventory revisions.
    public int NextLocalInventoryRevision(int peer)
    {
        // Write the incremented value back even when a counter exists.
        var next = lastLocalInventoryRevision.TryGetValue(peer, out var cur) ? cur + 1 : 1;
        lastLocalInventoryRevision[peer] = next;
        return next;
    }
    /// <summary>Seed the local counter from a host profile or reconciliation.</summary>
    public void SeedLocalInventoryRevision(int peer, int revision)
    {
        if (peer <= 0) return;
        if (revision < 0) revision = 0;
        lastLocalInventoryRevision[peer] = revision;
    }
    public int GetLocalInventoryRevision(int peer)
    {
        return lastLocalInventoryRevision.TryGetValue(peer, out var cur) ? cur : 0;
    }
    private readonly Dictionary<int, int> lastLocalInventoryRevision = new Dictionary<int, int>();

    // Cache the most recent host revision for each shared container.
    private readonly Dictionary<EntityId, uint> clientContainerRevisions = new Dictionary<EntityId, uint>();
    public uint GetClientContainerRevision(EntityId id) { uint v; return clientContainerRevisions.TryGetValue(id, out v) ? v : 0; }
    public void SeedClientContainerRevision(EntityId id, uint rev) { if (rev == 0) rev = 1; if (rev > GetClientContainerRevision(id)) clientContainerRevisions[id] = rev; }

    // Suppress legacy inventory and cursor requests on the client.
    private void WarnLegacyAuthorityAction(int peer, ActionKindWire kind)
    {
        if (peer <= 0) return;
        log?.LogWarning($"[LEGACY-AUTH] peer={peer} sent legacy action {kind}. Use a state update or a commit.");
    }

    // Mark locally changed inventories for the next update.
    private bool inventoryDirty;
    private readonly HashSet<EntityId> containerDirty = new HashSet<EntityId>();
    private float nextDirtyReportAt;
    internal void ForgetPickedInventory(EntityId id)
    {
        lock (containerDirty) containerDirty.Remove(id);
        if (id.IsPersistent) reportedRemoval.Add(unchecked((long)id.Value));
    }
    public void MarkContainerOrInventoryChangedEx(Inventory? inv)
    {
        // Remote replay must never mark inventories dirty.
        if (inv == null || !IsClient || clientSession == null || replication.ApplyingRemote) return;
        var invType = inv.invType;
        if (invType == Inventory.InvType.playerInv || invType == Inventory.InvType.hotbar) { inventoryDirty = true; return; }
        if (invType == Inventory.InvType.itemInv || invType == Inventory.InvType.deathDrop || DarkwoodEntityStateAdapter.IsShared(inv))
        {
            if (replication.TryGetId(inv, out var id)) lock (containerDirty) containerDirty.Add(id);
        }
    }
    public void TickDirtyReport()
    {
        if (!IsClient || clientSession == null || clientSession.Session.Lifecycle.State != ConnectionState.Ready) return;
        if (Time.unscaledTime < nextDirtyReportAt) return;
        bool haveDirty;
        lock (containerDirty) haveDirty = inventoryDirty || containerDirty.Count > 0;
        if (!haveDirty) return;
        // The picked-up item temporarily belongs to neither slot. Commit only
        // after placement, return or drop, never the transient missing item.
        if (!InvItemClass.isNull(Singleton<Controller>.Instance?.pickedUpItem)) return;
        // Submit related player and container changes in a single transaction.
        var selfPeer = clientSession.PeerId;
        var invRev = NextLocalInventoryRevision(selfPeer);
        // Quick transfer may notify only the source container. Capture the owner
        // unconditionally so that its removal and the matching gain share one ACK.
        PlayerInventoryStatePayload owner;
        var containerPairs = new List<KeyValuePair<EntityId, InventorySlotWire[]>>();
        try
        {
            owner = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
            if (owner.Backpack.Length == 0 || owner.Hotbar.Length == 0)
                throw new InvalidOperationException("Player inventory is not ready");
            lock (containerDirty)
            {
                foreach (var cid in containerDirty)
                {
                    if (!replication.TryGetInventory(cid, out var ci) || ci == null || ci.slots == null)
                        throw new InvalidOperationException($"Missing shared inventory {cid}");
                    var snap = DarkwoodWorldAuthorityService.CaptureInventorySnapshot(ci, cid);
                    containerPairs.Add(new KeyValuePair<EntityId, InventorySlotWire[]>(cid, snap.Slots));
                }
            }
        }
        catch (Exception error)
        {
            nextDirtyReportAt = Time.unscaledTime + 0.4f;
            log?.LogWarning($"[SYNC] inventory capture deferred: {error.Message}");
            return;
        }
        try
        {
            if (containerPairs.Count > 0)
            {
                // Use the last confirmed container revision as the transaction base.
                var tid = Guid.NewGuid();
                var cms = new ContainerMutation[containerPairs.Count];
                for (var i = 0; i < containerPairs.Count; i++)
                {
                    var cid = containerPairs[i].Key;
                    uint baseRev = GetClientContainerRevision(cid);
                    if (baseRev == 0) baseRev = replication.GetContainerRevision(cid); // Use the host revision if the local cache is empty.
                    if (baseRev == 0) baseRev = 1; // Both peers start a new container at revision one.
                    cms[i] = new ContainerMutation(cid.Value, cid.IsPersistent, baseRev, containerPairs[i].Value ?? Array.Empty<InventorySlotWire>());
                    log?.LogInfo($"[TX-BEGIN] peer={selfPeer} container=0x{cid.Value:X8} base={baseRev} type=player+container");
                }
                var tx = new InventoryTransactionCommitMessage(tid, selfPeer, invRev, owner.Backpack, owner.Hotbar, cms);
                clientSession.Send(ProtocolMessageType.InventoryTransactionCommit, ReplicationProtocolCodec.Encode(tx));
                log?.LogInfo($"[TX-SEND] peer={selfPeer} tid={tid} playerRev={invRev} containers={cms.Length} sent atomic transaction.");
            }
            else
            {
                // Use a plain inventory commit when no container changed.
                clientSession.Send(ProtocolMessageType.InventoryCommit, ReplicationProtocolCodec.Encode(new InventoryCommitMessage(selfPeer, invRev, owner.Backpack, owner.Hotbar)));
                log?.LogInfo($"[INV-COMMIT] peer={selfPeer} rev={invRev} sent player inventory only.");
            }
            inventoryDirty = false;
            lock (containerDirty)
                foreach (var pair in containerPairs) containerDirty.Remove(pair.Key);
        }
        catch (Exception error) { log?.LogWarning($"[SYNC] Failed to send pending changes: {error.Message}"); }
        nextDirtyReportAt = Time.unscaledTime + 0.4f;
    }

    // Log host cursor state transitions.
    private void LogHeldState(int peer,string oldState,string newState,string source,string item,int amount,string requestId)
        => log?.LogInfo($"[HELD-STATE] peer={peer} old={oldState} new={newState} source={source} item={item} amount={amount} requestId={requestId}");

    // Resolve a held item against the destination container.
    private void HandleHeldToContainerRequest(int peer, ActionRequestMessage request)
    {
        WarnLegacyAuthorityAction(peer, ActionKindWire.HeldToContainer);
        if (peer > 0) { log?.LogWarning($"[LEGACY-AUTH] peer={peer} sent legacy HeldToContainer. Submit an inventory transaction."); RejectAction(peer, request, "LEGACY_ACTION_DISABLED", 0); return; }

        HeldToContainerPayload payload;
        try { payload = ReplicationProtocolCodec.DecodeHeldToContainer(request.Payload); }
        catch (Exception error) { RejectAction(peer, request, "INVALID_HELD_TO_CONTAINER", 0); log?.LogWarning($"HeldToContainer payload rejected from peer {peer}: {error.Message}"); return; }
        if (!HeldItems.TryGetValue(peer, out var held) || held.IsEmpty) { RejectAction(peer, request, "NOT_HOLDING", 0); return; }
        var id = new EntityId(request.TargetValue, request.TargetPersistent);
        if (!replication.TryGetInventory(id, out var container)) { RejectAction(peer, request, "CONTAINER_NOT_FOUND", 0); return; }
        if (!DarkwoodEntityStateAdapter.IsShared(container)) { RejectAction(peer, request, "NOT_SHARED_CONTAINER", 0); return; }
        if (payload.SlotIndex < 0 || payload.SlotIndex >= container.slots.Count) { RejectAction(peer, request, "INVALID_TARGET_SLOT", 0); return; }
        var slot = container.slots[payload.SlotIndex];
        var before = (slot.invItem != null && !InvItemClass.isNull(slot.invItem)) ? $"{slot.invItem.type} x{slot.invItem.amount}" : "empty";
        var incoming = DarkwoodInventoryAdapter.Restore(held.Type, held.Durability, held.Amount, (InvItem.ModifierQuality)held.Quality, held.Recipe, held.Equipment);
        string resultKind;
        var heldAfter = new HeldItemStatePayload(string.Empty, 0, 0f, 0, false);
        if (slot.invItem == null || InvItemClass.isNull(slot.invItem))
        {
            // Place directly in the empty slot.
            slot.invItem = new InvItemClass(incoming);
            try { slot.invItem.initialize(slot); } catch (Exception) { }
            resultKind = "Placed";
        }
        else if (slot.invItem.baseClass != null && slot.invItem.baseClass.stackable && slot.invItem.type == held.Type)
        {
            // Merge only if the entire stack fits.
            var room = slot.invItem.baseClass.maxAmount - slot.invItem.amount;
            if (held.Amount > room) { RejectAction(peer, request, "SLOT_OCCUPIED", 0); return; }
            slot.invItem.amount += held.Amount;
            try { slot.invItem.refresh(); } catch (Exception) { }
            resultKind = "Stacked";
        }
        else
        {
            // Swap the old slot contents onto the cursor.
            var old = slot.invItem;
            heldAfter = new HeldItemStatePayload(old.type, old.amount, old.durability, (int)old.modifierQuality, old.isRecipe, DarkwoodInventoryAdapter.Equipment(old));
            slot.invItem = new InvItemClass(incoming);
            try { slot.invItem.initialize(slot); } catch (Exception) { }
            resultKind = "Swapped";
        }
        // Record the resulting cursor state.
        if (heldAfter.IsEmpty) HeldItems.Remove(peer);
        else HeldItems[peer] = heldAfter;
        try { container.refreshItems(); } catch (Exception) { }
        var after = (slot.invItem != null && !InvItemClass.isNull(slot.invItem)) ? $"{slot.invItem.type} x{slot.invItem.amount}" : "empty";
        // Queue the reply before changing the client's source slot so replay can use it.
        var ack = new ActionResultMessage(request.RequestId, request.Kind, request.TargetValue, request.TargetPersistent, 0, ReplicationProtocolCodec.Encode(heldAfter));
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId, true, new StateVersion(0), string.Empty))); acceptedActions++;
        cachedActionResults[request.RequestId] = ack; cachedActionOwners[request.RequestId] = peer;
        Queue(peer, ProtocolMessageType.ActionResult, ReplicationProtocolCodec.Encode(ack));
        try
        {
            var state = replication.CaptureAuthoritativeInventory(id);
            BroadcastInventory(state);
            log?.LogInfo($"[CONTAINER] action=HeldToContainer peer={peer} containerId={id.Value:X8} slot={payload.SlotIndex} before={before} after={after} result={resultKind} broadcastSlots={state.Slots.Length}");
        }
        catch (Exception error) { log?.LogWarning($"[CONTAINER] Failed to broadcast container after placement: {error.Message}"); }
        LogHeldState(peer, "Holding", heldAfter.IsEmpty ? "Empty" : "Holding", "SharedContainer", heldAfter.IsEmpty ? held.Type : heldAfter.Type, heldAfter.IsEmpty ? held.Amount : heldAfter.Amount, request.RequestId.ToString());
        log?.LogInfo($"[HELD] Placement accepted: peer {peer} moved {held.Type} x{held.Amount} to {id.Value:X8}:{payload.SlotIndex} result={resultKind}.");
    }

    // Grab an entire backpack or hotbar slot onto the cursor.
    private void HandlePlayerGrabRequest(int peer, ActionRequestMessage request)
    {
        WarnLegacyAuthorityAction(peer, ActionKindWire.PlayerGrab);
        if (peer > 0) { log?.LogWarning($"[LEGACY-AUTH] peer={peer} sent legacy PlayerGrab. Submit an inventory transaction."); RejectAction(peer, request, "LEGACY_ACTION_DISABLED", 0); return; }

        PlayerGrabPayload payload;
        try { payload = ReplicationProtocolCodec.DecodePlayerGrab(request.Payload); }
        catch (Exception error) { RejectAction(peer, request, "INVALID_PLAYER_GRAB", 0); log?.LogWarning($"PlayerGrab payload rejected from peer {peer}: {error.Message}"); return; }
        if (HeldItems.ContainsKey(peer)) { RejectAction(peer, request, "ALREADY_HOLDING", 0); return; }
        if (!Players.TryGetInventory(peer, out var shadow)) { RejectAction(peer, request, "PLAYER_INVENTORY_MISSING", 0); return; }
        // Require a known inventory layout before reading slots.
        if (!shadow.TopologyReady) { RejectAction(peer, request, "PLAYER_INVENTORY_NOT_READY", 0); return; }
        if (!shadow.TryPeek(payload.FromHotbar, payload.SlotIndex, -1, out var source)) { RejectAction(peer, request, "PLAYER_SLOT_EMPTY", 0); return; }
        var held = new HeldItemStatePayload(source.Type, source.Amount, source.Durability, source.Quality, source.Recipe, source.Equipment);
        // Clear the mirror slot before recording the held stack.
        if (!shadow.Remove(payload.FromHotbar, payload.SlotIndex, source.Amount)) { RejectAction(peer, request, "SLOT_MUTATION_FAILED", 0); return; }
        HeldItems[peer] = held;
        var ack = new ActionResultMessage(request.RequestId, request.Kind, 0, false, 0, ReplicationProtocolCodec.Encode(held));
        cachedActionResults[request.RequestId] = ack; cachedActionOwners[request.RequestId] = peer;
        Queue(peer, ProtocolMessageType.ActionResult, ReplicationProtocolCodec.Encode(ack));
        Queue(peer, ProtocolMessageType.PlayerInventoryState, ReplicationProtocolCodec.Encode(shadow.CaptureState(peer)));
        LogHeldState(peer, "Empty", "Holding", "PlayerInventory", held.Type, held.Amount, request.RequestId.ToString());
        log?.LogInfo($"[HELD] player-grab accepted: peer {peer}, source={(payload.FromHotbar ? "hotbar" : "playerInv")}:{payload.SlotIndex}, {held.Type} x{held.Amount} moved to the cursor.");
    }

    private void HandleContainerPutRequest(int peer,ActionRequestMessage request)
    {
        ContainerPutPayload payload;
        try{payload=ReplicationProtocolCodec.DecodeContainerPut(request.Payload);}
        catch(Exception error){RejectAction(peer,request,"INVALID_PUT_PAYLOAD",0);log?.LogWarning($"ContainerPut payload rejected from peer {peer}: {error.Message}");return;}
        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetInventory(id,out var container)){RejectAction(peer,request,"CONTAINER_NOT_FOUND",0);return;}
        if(!DarkwoodEntityStateAdapter.IsShared(container)){RejectAction(peer,request,"NOT_SHARED_CONTAINER",0);return;}
        if(!Players.TryGetInventory(peer,out var shadow)){RejectAction(peer,request,"PLAYER_INVENTORY_MISSING",0);return;}
        if(!shadow.TryPeek(payload.Hotbar,payload.SlotIndex,payload.Amount,out var source)){RejectAction(peer,request,"PLAYER_SLOT_EMPTY",0);return;}
        if(!shadow.Remove(payload.Hotbar,payload.SlotIndex,payload.Amount)){RejectAction(peer,request,"INSUFFICIENT_AMOUNT",0);return;}
        var item=DarkwoodInventoryAdapter.Restore(source.Type,source.Durability,source.Amount,(InvItem.ModifierQuality)source.Quality,source.Recipe,source.Equipment);
        // Stack matching items or fill an empty target slot.
        var targetSlot=payload.DestinationSlotIndex;
        if(targetSlot<0||targetSlot>=container.slots.Count){targetSlot=0;}
        var dest=container.slots[targetSlot];
        if(!InvItemClass.isNull(dest.invItem)&&string.Equals(dest.invItem.type,item.type,StringComparison.Ordinal)&&dest.invItem.baseClass!=null&&dest.invItem.baseClass.stackable)
        {
            dest.invItem.amount+=item.amount;dest.invItem.refresh();
        }
        else
        {
            dest.inventory=container;
            dest.createItem(item);
        }
        container.refreshItems();
        var state=replication.CaptureAuthoritativeInventory(id);
        BroadcastInventory(state);
        var result=new ActionResultMessage(request.RequestId,request.Kind,id.Value,id.IsPersistent,state.Revision,ReplicationProtocolCodec.Encode(shadow.CaptureState(peer)));
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(state.Revision),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result;cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result));
        log?.LogInfo($"ContainerPut accepted {request.RequestId}: peer {peer}, {item.type} x{payload.Amount}, container {id}, slot {targetSlot}.");
    }

    private void HandleDropRequest(int peer,ActionRequestMessage request)
    {
        WarnLegacyAuthorityAction(peer, ActionKindWire.DropItem);
        if (peer > 0) { log?.LogWarning($"[LEGACY-AUTH] peer={peer} sent legacy DropItem. Use a drop commit."); RejectAction(peer, request, "LEGACY_ACTION_DISABLED", 0); return; }

        DropItemPayload payload;
        try{payload=ReplicationProtocolCodec.DecodeDropItem(request.Payload);}
        catch(Exception error){RejectAction(peer,request,"INVALID_DROP_PAYLOAD",0);log?.LogWarning($"Drop payload rejected from peer {peer}: {error.Message}");return;}
        var result=World.DropItem(peer,payload,request,(p,req,code,rev)=>RejectAction(p,req,code,rev));
        if(result==null)return;
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(result.Value.Revision),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result.Value;cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result.Value));
    }

    private void HandleAttackRequest(int peer,ActionRequestMessage request)
    {
        AttackPayload attack;
        try{attack=ReplicationProtocolCodec.DecodeAttack(request.Payload);}
        catch(Exception error){RejectAction(peer,request,"INVALID_ATTACK_PAYLOAD",0);log?.LogWarning($"Attack payload rejected from peer {peer}: {error.Message}");return;}
        if(!Players.TryGetRemotePosition(peer,out var pose)){RejectAction(peer,request,"PLAYER_POSE_MISSING",0);return;}
        if(!Combat.TryConsumeAttack(peer,AttackCooldownSeconds)){RejectAction(peer,request,"RATE_LIMITED",0);return;}
        // Resolve the attack along the direction reported by the player.
        if(!Players.TryGetInventory(peer,out var shadow)){RejectAction(peer,request,"PLAYER_INVENTORY_MISSING",0);return;}
        if(!shadow.TryPeek(attack.FromHotbar,attack.SlotIndex,-1,out var weapon)){RejectAction(peer,request,"PLAYER_SLOT_EMPTY",0);return;}
        // Damage is derived from the HOST's game data for the shadow weapon type; the client never sends damage values.
        InvItemClass weaponClass;
        try{weaponClass=DarkwoodInventoryAdapter.Restore(weapon.Type,weapon.Durability,weapon.Amount,(InvItem.ModifierQuality)weapon.Quality,weapon.Recipe,weapon.Equipment);}
        catch(Exception){RejectAction(peer,request,"UNKNOWN_ITEM_TYPE",0);return;}
        if(weaponClass==null||weaponClass.baseClass==null||!weaponClass.baseClass.isMelee){RejectAction(peer,request,"NOT_MELEE",0);return;}
        var special=attack.AttackKind==2;
        var damage=weaponClass.getModdedDamage(special?weaponClass.baseClass.specialDamage:weaponClass.baseClass.damage);
        var barricadeDamage=weaponClass.getModdedDamage(special?weaponClass.baseClass.specialBarricadeDamage:weaponClass.baseClass.barricadeDamage);
        var durabilityDrain=weaponClass.getModdedDurabilityDrain(special?weaponClass.baseClass.specialDamageDurabilityDrain:weaponClass.baseClass.damageDurabilityDrain);
        if(damage<=0&&barricadeDamage<=0){RejectAction(peer,request,"NO_DAMAGE",0);return;}
        var dir=new Vector3(attack.DirX,0f,attack.DirZ);
        if(dir.sqrMagnitude<0.0001f)dir=Vector3.forward;else dir.Normalize();
        var target=Combat.ResolveMeleeTarget(pose,dir); bool struckPlayer=DarkwoodTogether.Fix.PeerSwing(peer,pose,dir,damage,target); if(struckPlayer)target=null;
        if(target!=null)Combat.ApplyMeleeDamage(target,Combat.GetAttackAnchor(peer,pose).transform,damage,barricadeDamage,weaponClass.baseClass.canCutInHalf);
        if((struckPlayer || target!=null) && durabilityDrain>0)shadow.DrainDurability(attack.FromHotbar,attack.SlotIndex,durabilityDrain);
        ulong resultValue=0;var resultPersistent=false;
        if(target!=null&&replication.TryGetId(target,out var hitId)){resultValue=hitId.Value;resultPersistent=hitId.IsPersistent;}
        var result=new ActionResultMessage(request.RequestId,request.Kind,resultValue,resultPersistent,0,ReplicationProtocolCodec.Encode(shadow.CaptureState(peer)));
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(0),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result;cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result));
        if(target!=null){serverTick++;BroadcastEntityDelta(target);}
        log?.LogInfo($"Host approved attack {request.RequestId} by player {peer}, {(special?"special":"normal")} melee weapon {weapon.Type}, target {(target!=null?target.GetType().Name:"none")}, damage {damage}, durability cost {durabilityDrain}.");
    }

    private void HandleDoorInteractRequest(int peer,ActionRequestMessage request)
    {
        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetComponent(id,out var component)||!(component is Door door)){RejectAction(peer,request,"DOOR_NOT_FOUND",0);return;}
        if(!Players.TryGetRemotePosition(peer,out var pose)){RejectAction(peer,request,"PLAYER_POSE_MISSING",0);return;}
        // The client already performed the action. Mirror it on the host.
        if(!ResolveDoor(peer,door,pose,request)){ RejectAction(peer,request,"DOOR_UNAVAILABLE",0); BroadcastEntityDelta(door); return; } AcceptInteract(peer,request,id,door,0);
        log?.LogInfo($"Host approved interaction {request.RequestId} by player {peer} with door {id}.");
    }

    private void HandleWindowInteractRequest(int peer,ActionRequestMessage request)
    {
        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetComponent(id,out var component)||!(component is Window window)){RejectAction(peer,request,"WINDOW_NOT_FOUND",0);return;}
        // Apply the client's result and broadcast the updated state.
        var interact=ReplicationProtocolCodec.DecodeInteract(request.Payload);
        window.barricade(interact.ValueA,true);
        AcceptInteract(peer,request,id,window,0);
        log?.LogInfo($"Host applied barricade {request.RequestId} by player {peer} to window {id} with durability {interact.ValueA}.");
    }

    private void HandleItemActivateRequest(int peer,ActionRequestMessage request)
    {
        var id=new EntityId(request.TargetValue,request.TargetPersistent);
        if(!replication.TryGetComponent(id,out var component)||!(component is Item item)){
            var itemCount=0;foreach(var pair in replication.Entities())if(pair.Value is Item)itemCount++;
            log?.LogWarning($"ITEM_NOT_FOUND request {id.Value:X16}:{(id.IsPersistent?1:0)} host entries={registry?.Count ?? 0} items={itemCount} kind={request.Kind} revision={request.ExpectedRevision}.");
            RejectAction(peer,request,"ITEM_NOT_FOUND",0);return;
        }
        // Set the reported power state directly to avoid activating the item twice.
        var interact=ReplicationProtocolCodec.DecodeInteract(request.Payload);
        item.isOn = interact.ValueA != 0;
        AcceptInteract(peer,request,id,item,0);
        var gen = component.GetComponentInChildren<Generator>(true);
        if (item.isLight) try { Actions?.BroadcastExecuted(this, id, DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions.ActionSyncManager.Keys.LampToggle, new byte[] { (byte)(item.isOn ? 1 : 0) }, peer); } catch (Exception) { }
        log?.LogInfo($"Host applied item toggle {request.RequestId} player={peer} item={id} name={item.name} isOn={item.isOn} isGenerator={gen != null}. {(gen != null ? "[GEN-INFO] Received a generator state via ItemActivate. The host did not run the native power routine." : "")}");
    }

    private void AcceptInteract(int peer,ActionRequestMessage request,EntityId id,Component target,ulong revision)
    {
        var result=new ActionResultMessage(request.RequestId,request.Kind,id.Value,id.IsPersistent,revision,Array.Empty<byte>());
        RemoveEvictedAction(actionCache.Store(new NetworkActionResult(request.RequestId,true,new StateVersion(revision),string.Empty)));acceptedActions++;
        cachedActionResults[request.RequestId]=result;cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(result));
        serverTick++;BroadcastEntityDelta(target);
    }

    private void SendEntityState(int peer,Component target)
    {
        var states=replication.CaptureEntities(new[]{target});
        if(states.Length==0)return;
        var delta=ReplicationProtocolCodec.Encode(new EntityDeltaMessage(CurrentScene,serverTick,states,Array.Empty<EntityStateWire>()));
        Queue(peer,ProtocolMessageType.EntityDelta,delta);
    }
}

