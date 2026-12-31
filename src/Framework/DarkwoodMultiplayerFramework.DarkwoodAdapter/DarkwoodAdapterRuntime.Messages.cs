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
    [System.Obsolete("Legacy authority path; not used in Trusted Client mode (P0-12).")]
    public bool TryRequestContainerTake(InvSlot slot)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||slot==null||InvItemClass.isNull(slot.invItem))return false;
        if(!TryGetEntityId(slot.inventory,out var containerId))return false;
        var slotIndex=slot.inventory!=null?slot.inventory.slots.IndexOf(slot):-1;
        if(slotIndex<0)return false;
        var payload=new ContainerTakePayload(slotIndex,Math.Max(1,slot.itemAmount));
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.ContainerTake,containerId.Value,containerId.IsPersistent,0,ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"ContainerTake request {request.RequestId} sent: container {containerId}, slot {slotIndex}, amount {payload.Amount}.");
        return true;
    }

    [System.Obsolete("Legacy authority path; not used in Trusted Client mode (P0-12).")]
    public bool TryRequestContainerPut(InvSlot slot,Inventory targetContainer,int targetSlot)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||slot==null||InvItemClass.isNull(slot.invItem))return false;
        if(!TryGetEntityId(targetContainer,out var containerId))return false;
        var fromHotbar=slot.inventory!=null&&slot.inventory.invType==Inventory.InvType.hotbar;
        var sourceSlot=slot.inventory!=null?slot.inventory.slots.IndexOf(slot):-1;
        if(sourceSlot<0)return false;
        var payload=new ContainerPutPayload(fromHotbar,sourceSlot,targetSlot,Math.Max(1,slot.itemAmount));
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.ContainerPut,containerId.Value,containerId.IsPersistent,0,ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"ContainerPut request {request.RequestId} sent: container {containerId}, slot {sourceSlot}->{targetSlot}, amount {payload.Amount}.");
        return true;
    }

    [System.Obsolete("Legacy authority path; not used in Trusted Client mode (P0-12).")]
    public bool TryRequestDrop(DropItemPayload payload)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready)return false;
        if(payload.SlotIndex<0&&payload.Origin==DropOriginWire.PlayerSlot)return false;
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.DropItem,0,false,0,ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"[RUNTIME] Drop request {request.RequestId} sent: origin={payload.Origin} hotbar={payload.FromHotbar} slot={payload.SlotIndex} amount={payload.Amount}.");
        return true;
    }

    // Ask the host to move a shared stack to the cursor.
    [System.Obsolete("Legacy authority path; not used in Trusted Client mode (P0-12).")]
    public bool TryRequestContainerGrab(InvSlot slot)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||slot==null||InvItemClass.isNull(slot.invItem))return false;
        var inventory=slot.inventory;
        if(inventory==null||!DarkwoodEntityStateAdapter.IsShared(inventory))return false;
        if(!TryGetEntityId(inventory,out var containerId))return false;
        var slotIndex = inventory.slots.IndexOf(slot);
        if (slotIndex < 0) return false;
        // Native grabItem takes the entire stack.
        var payload = new ContainerGrabPayload(slotIndex, Math.Max(1, slot.invItem.amount));
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.ContainerGrab,containerId.Value,containerId.IsPersistent,0,ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId]=request;
        // Capture the whole source slot before the host empties it.
        if (slot.invItem != null && !InvItemClass.isNull(slot.invItem)) pendingGrabSnapshots[request.RequestId] = new InvItemClass(slot.invItem);
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"[HELD] grab request: source={containerId} slot={slotIndex} type={(slot.invItem!=null?slot.invItem.type:"?")} amount={payload.Amount} uiPresent={(slot.invItem!=null&&slot.invItem.UIInvItem!=null)} sourceSlotPresent={(slot.invItem!=null&&slot.invItem.slot!=null)}.");
        return true;
    }

    // Place the held item in a specific player slot.
    [System.Obsolete("Legacy authority path; not used in Trusted Client mode (P0-12).")]
    public bool TryRequestPlayerGrab(InvSlot slot)
    {
        if (clientSession?.Session.Lifecycle.State != ConnectionState.Ready || slot == null) return false;
        if (slot.inventory == null || InvItemClass.isNull(slot.invItem)) return false;
        var idx = slot.inventory.slots.IndexOf(slot);
        if (idx < 0) return false;
        var hotbar = slot.inventory.invType == Inventory.InvType.hotbar;
        var payload = new PlayerGrabPayload(hotbar, idx);
        var request = new ActionRequestMessage(Guid.NewGuid(), clientSession.PeerId, ActionKindWire.PlayerGrab, 0, false, 0, ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId] = request;
        if (slot.invItem != null && !InvItemClass.isNull(slot.invItem)) pendingGrabSnapshots[request.RequestId] = new InvItemClass(slot.invItem);
        clientSession.Send(ProtocolMessageType.ActionRequest, ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"[HELD] player-grab request: {(hotbar ? "hotbar" : "playerInv")}:{idx} {slot.invItem.type} x{slot.invItem.amount}.");
        return true;
    }

    // The host chooses between placing, stacking and swapping.
    [System.Obsolete("Legacy authority path; not used in Trusted Client mode (P0-12).")]
    public bool TryRequestHeldToContainer(EntityId containerId, int slotIndex)
    {
        if (clientSession?.Session.Lifecycle.State != ConnectionState.Ready || !IsMultiplayerActive) return false;
        if (InvItemClass.isNull(Singleton<Controller>.Instance?.pickedUpItem)) return false;
        var payload = new HeldToContainerPayload(slotIndex);
        var request = new ActionRequestMessage(Guid.NewGuid(), clientSession.PeerId, ActionKindWire.HeldToContainer, containerId.Value, containerId.IsPersistent, 0, ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId] = request;
        clientSession.Send(ProtocolMessageType.ActionRequest, ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"[CONTAINER] Held item to container {containerId}:{slotIndex}, {Singleton<Controller>.Instance.pickedUpItem.type} x{Singleton<Controller>.Instance.pickedUpItem.amount}.");
        return true;
    }

    // Request an interaction and broadcast its result after the native call.
    public bool TryRequestStateObjectInteract(EntityId id, string interaction)
    {
        if (clientSession?.Session.Lifecycle.State != ConnectionState.Ready || !IsMultiplayerActive)
        {
            log?.LogWarning($"[INTENT] Blocked interaction id={id} interaction={interaction} state={clientSession?.Session.Lifecycle.State} active={IsMultiplayerActive}");
            return false;
        }
        var payload = new StateObjectIntentPayload(interaction);
        var request = new ActionRequestMessage(Guid.NewGuid(), clientSession.PeerId, ActionKindWire.StateObjectInteract, id.Value, id.IsPersistent, 0, ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId] = request;
        clientSession.Send(ProtocolMessageType.ActionRequest, ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"[INTENT] World object {id} interaction={interaction}");
        return true;
    }

    [System.Obsolete("Legacy authority path; not used in Trusted Client mode (P0-12).")]
    public bool TryRequestHeldToInventory(bool fromHotbar, int targetSlot)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready)return false;
        var payload=new HeldToInventoryPayload(fromHotbar,targetSlot);
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.HeldToInventory,0,false,0,ReplicationProtocolCodec.Encode(payload));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"[HELD] place-intent target={(fromHotbar?"hotbar":"playerInv")}:{targetSlot} (HeldToInventory).");
        return true;
    }

    public bool TryRequestItemActivate(Item item)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||item==null)return false;
        if(!replication.TryGetId(item,out var id)){log?.LogWarning("Item activate was not sent because the item has no registered EntityId.");return false;}
        ulong expectedRevision=0;
        if(replication.TryGetState(id,out var state))expectedRevision=state.Revision;
        // Report the final switch state so the host can apply it without toggling again.
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.ItemActivate,id.Value,id.IsPersistent,expectedRevision,ReplicationProtocolCodec.Encode(new InteractPayload(item.isOn?1:0)));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"Item activate request {request.RequestId} sent for {id}, isOn {(item.isOn?1:0)}, revision {expectedRevision}.");
        return true;
    }

    public void NotifyHostContainerChanged(Inventory inventory)
    {
        if(hostSession==null||readyPeers.Count==0||inventory==null||replication.ApplyingRemote)return;
        if(!replication.TryGetId(inventory,out var id))return;
        try{BroadcastInventory(replication.CaptureAuthoritativeInventory(id));}
        catch(Exception error){log?.LogWarning($"Failed to publish host container mutation for {id}: {error.Message}");}
    }

    /// <summary>Prefer the vanilla base spawn and fall back to the host position.</summary>
    internal Vector3 DefaultSpawnPoint()
    {
        try
        {
            var worldGen=Singleton<WorldGenerator>.Instance;
            if(worldGen!=null&&worldGen.playerBase!=null)
            {
                var location=worldGen.playerBase.GetComponent<Location>();
                if(location!=null&&location.playerSpawn!=null)return location.playerSpawn.transform.position;
            }
        }
        catch(Exception error){log?.LogWarning($"Failed to read the default spawn: {error.Message}");}
        var player=Player.Instance;
        return player!=null?player.transform.position:Vector3.zero;
    }

    /// <summary>Create a client proxy with AI frozen and register it for movement updates.</summary>
}

