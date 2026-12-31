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
    private void BroadcastEntityDelta(Component target)
    {
        var states=replication.CaptureEntities(new[]{target});
        if(states.Length==0)return;
        var delta=ReplicationProtocolCodec.Encode(new EntityDeltaMessage(CurrentScene,serverTick,states,Array.Empty<EntityStateWire>()));
        JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.EntityDelta,delta);
        foreach(var readyPeer in readyPeers.ToArray())Queue(readyPeer,ProtocolMessageType.EntityDelta,delta);
    }

    private static bool TryAddToContainer(Inventory inventory,DarkwoodPlayerInventoryShadow.Item source,int destinationSlotIndex)
    {
        if(inventory?.slots==null||string.IsNullOrEmpty(source.Type)||source.Amount<=0)return false;
        if(destinationSlotIndex>=0)
        {
            if(destinationSlotIndex>=inventory.slots.Count)return false;
            var destination=inventory.slots[destinationSlotIndex];if(destination==null)return false;
            var item=destination.invItem;
            if(item==null||InvItemClass.isNull(item))
            {
                if(source.Stackable&&source.Amount>Math.Max(1,source.MaxAmount))return false;
                destination.createItem(DarkwoodInventoryAdapter.Restore(source.Type, source.Durability, source.Amount, (InvItem.ModifierQuality)source.Quality,source.Recipe,source.Equipment));return true;
            }
            if(!source.Stackable||item.type!=source.Type||item.baseClass==null||!item.baseClass.stackable)return false;
            var capacity=Math.Max(0,Math.Max(1,item.baseClass.maxAmount)-item.amount);if(capacity<source.Amount)return false;
            var incomingExact=DarkwoodInventoryAdapter.Restore(source.Type,source.Durability,source.Amount,(InvItem.ModifierQuality)source.Quality,source.Recipe,source.Equipment);
            item.durability=InvItemClass.getStackedDurability(item,incomingExact,source.Amount);item.amount+=source.Amount;item.refresh();return true;
        }
        var remaining=source.Amount;
        if(source.Stackable)
        {
            foreach(var slot in inventory.slots)
            {
                var item=slot?.invItem;
                if(item==null||InvItemClass.isNull(item)||item.type!=source.Type||item.baseClass==null||!item.baseClass.stackable)continue;
                remaining-=Math.Max(0,Math.Max(1,item.baseClass.maxAmount)-item.amount);
                if(remaining<=0)break;
            }
        }
        if(remaining>0)
        {
            var empty=0;foreach(var slot in inventory.slots)if(slot!=null&&InvItemClass.isNull(slot.invItem))empty++;
            var perSlot=source.Stackable?Math.Max(1,source.MaxAmount):source.Amount;
            if((long)empty*perSlot<remaining)return false;
        }

        remaining=source.Amount;
        var incoming=DarkwoodInventoryAdapter.Restore(source.Type,source.Durability,source.Amount,(InvItem.ModifierQuality)source.Quality,source.Recipe,source.Equipment);
        if(source.Stackable)
        {
            foreach(var slot in inventory.slots)
            {
                var item=slot?.invItem;
                if(remaining<=0)break;
                if(item==null||InvItemClass.isNull(item)||item.type!=source.Type||item.baseClass==null||!item.baseClass.stackable)continue;
                var amount=Math.Min(remaining,Math.Max(0,Math.Max(1,item.baseClass.maxAmount)-item.amount));
                if(amount<=0)continue;
                item.durability=InvItemClass.getStackedDurability(item,incoming,amount);item.amount+=amount;item.refresh();remaining-=amount;
            }
        }
        foreach(var slot in inventory.slots)
        {
            if(remaining<=0)break;
            if(slot==null||!InvItemClass.isNull(slot.invItem))continue;
            var amount=source.Stackable?Math.Min(remaining,Math.Max(1,source.MaxAmount)):remaining;
            slot.createItem(DarkwoodInventoryAdapter.Restore(source.Type, source.Durability, amount, (InvItem.ModifierQuality)source.Quality,source.Recipe,source.Equipment));remaining-=amount;
        }
        return remaining==0;
    }

    private void RejectAction(int peer,ActionRequestMessage request,string error,ulong revision)
    {
        var result=new NetworkActionResult(request.RequestId,false,new StateVersion(revision),error);RemoveEvictedAction(actionCache.Store(result));rejectedActions++;
        var rejected=new ActionRejectedMessage(request.RequestId,request.Kind,request.TargetValue,request.TargetPersistent,revision,error);cachedActionRejections[request.RequestId]=rejected;
        cachedActionOwners[request.RequestId]=peer;
        Queue(peer,ProtocolMessageType.ActionRejected,ReplicationProtocolCodec.Encode(rejected));
        log?.LogWarning($"Action rejected {request.RequestId}: peer {peer}, kind {request.Kind}, {error}, revision {revision}.");
    }

    private void SendCachedAction(int peer,ActionRequestMessage request,NetworkActionResult cached)
    {
        if(cached.Accepted && cachedActionResults.TryGetValue(request.RequestId,out var accepted))Queue(peer,ProtocolMessageType.ActionResult,ReplicationProtocolCodec.Encode(accepted));
        else if(!cached.Accepted && cachedActionRejections.TryGetValue(request.RequestId,out var rejected))Queue(peer,ProtocolMessageType.ActionRejected,ReplicationProtocolCodec.Encode(rejected));
        else Queue(peer,ProtocolMessageType.ActionRejected,ReplicationProtocolCodec.Encode(new ActionRejectedMessage(request.RequestId,request.Kind,request.TargetValue,request.TargetPersistent,cached.Version.Value,cached.Accepted?"CACHED_RESPONSE_MISSING":cached.ErrorCode)));
    }

    private void RemoveEvictedAction(Guid requestId)
    {
        if(requestId==Guid.Empty)return;
        cachedActionResults.Remove(requestId);
        cachedActionRejections.Remove(requestId);
        cachedActionOwners.Remove(requestId);
    }

    private readonly System.Collections.Generic.Dictionary<Guid, InvItemClass> pendingWeapons = new();
    private void HandleActionResult(ActionResultMessage result)
    {
        if(!pendingActions.TryGetValue(result.RequestId,out var req))return;
        pendingActions.Remove(result.RequestId);
        pendingGrabSnapshots.Remove(result.RequestId); // Use native replay for the UI.
        // Replay the accepted interaction in an authority scope.
        switch(result.Kind)
        {
            case ActionKindWire.Attack:
                // A delayed swing must not roll back an entire backpack or a
                // torch tick. Only reconcile wear on the matching weapon.
                if (!pendingWeapons.TryGetValue(result.RequestId, out var usedWeapon)) break;
                pendingWeapons.Remove(result.RequestId);
                if (result.TargetValue == 0 || result.Payload.Length == 0) break;
                var swing = ReplicationProtocolCodec.DecodeAttack(req.Payload);
                var after = ReplicationProtocolCodec.DecodePlayerInventoryState(result.Payload);
                var wire = swing.FromHotbar ? after.Hotbar : after.Backpack;
                var bag = swing.FromHotbar ? Player.Instance.Hotbar : Player.Instance.Inventory;
                var index = swing.SlotIndex;
                if (index < 0 || index >= wire.Length || index >= bag.slots.Count) break;
                var weapon = bag.slots[index].invItem;
                if (InvItemClass.isNull(weapon) || !ReferenceEquals(usedWeapon, weapon) || !weapon.baseClass.isMelee) break;
                var hit = wire[index];
                if (hit.Type != weapon.type && !string.IsNullOrEmpty(hit.Type)) break;
                var remaining = string.IsNullOrEmpty(hit.Type) ? 0f : hit.Durability;
                if (weapon.durability > remaining)
                {
                    weapon.drainDurability(weapon.durability - remaining);
                    MarkContainerOrInventoryChangedEx(bag);
                }
                break;
            case ActionKindWire.PadlockUnlock:
                if (Player.Instance != null)
                    Player.Instance.displayMessage(Language.Get("Playermsg_padlockSuccess", "UI"));
                break;
            case ActionKindWire.ContainerGrab: TryReplayContainerGrab(req,result); break;
            case ActionKindWire.PlayerGrab: TryReplayPlayerGrab(req,result); break;
            case ActionKindWire.Pickup:
                // A ground pickup goes directly into inventory. The reply includes the authoritative snapshot.
                if (result.Payload.Length > 0) try { ApplyPlayerInventory(ReplicationProtocolCodec.DecodePlayerInventoryState(result.Payload)); } catch (Exception) { }
                break;
            case ActionKindWire.HeldToContainer: ReplayHeldToContainer(req,result); break;
            case ActionKindWire.HeldToInventory: ReplayPlaceToDestination(req,result); break;
            case ActionKindWire.DropItem: ReplayDropCursorCleanup(); break;
            default:
                if(result.Payload.Length>0) try { ApplyPlayerInventory(ReplicationProtocolCodec.DecodePlayerInventoryState(result.Payload)); } catch (Exception) { }
                break;
        }
        log?.LogInfo($"Applied host result request={result.RequestId} type={result.Kind} target={result.TargetValue:X16} revision={result.Revision}.");
    }

    // Native inventory replay.
    private bool TryReplayContainerGrab(ActionRequestMessage req, ActionResultMessage result)
    {
        var id=new EntityId(req.TargetValue,req.TargetPersistent);
        var controller=Singleton<Controller>.Instance;
        if(controller==null||!InvItemClass.isNull(controller.pickedUpItem))return false;
        if(!replication.TryGetInventory(id,out var inv)){log?.LogWarning($"[REPLAY] ContainerGrab could not find local container {id}.");return false;}
        ContainerGrabPayload p; try{p=ReplicationProtocolCodec.DecodeContainerGrab(req.Payload);}catch(Exception){return false;}
        if(p.SlotIndex<0||p.SlotIndex>=inv.slots.Count)return false;
        var slot=inv.slots[p.SlotIndex];
        if(slot==null||InvItemClass.isNull(slot.invItem)){log?.LogWarning($"[REPLAY] ContainerGrab source slot {p.SlotIndex} already empty. Acknowledge before clearing it.");return false;}
        try{using(BeginAuthorityReplay()){slot.grabItem();}}catch(Exception error){log?.LogWarning($"[REPLAY] ContainerGrab grabItem failed: {error.Message}");return false;}
        DarkwoodAdapterRuntime.LogMessage($"[REPLAY] action=ContainerGrab source={id}:{p.SlotIndex} method=InvSlot.grabItem result=success");
        DumpCursor(controller.pickedUpItem);
        return true;
    }
    private bool TryReplayPlayerGrab(ActionRequestMessage req, ActionResultMessage result)
    {
        var controller=Singleton<Controller>.Instance;
        if(controller==null||!InvItemClass.isNull(controller.pickedUpItem))return false;
        PlayerGrabPayload p; try{p=ReplicationProtocolCodec.DecodePlayerGrab(req.Payload);}catch(Exception){return false;}
        var inv=p.FromHotbar?Player.Instance.Hotbar:Player.Instance.Inventory;
        if(inv==null||p.SlotIndex<0||p.SlotIndex>=inv.slots.Count)return false;
        var slot=inv.slots[p.SlotIndex];
        if(slot==null||InvItemClass.isNull(slot.invItem)){log?.LogWarning($"[REPLAY] PlayerGrab source slot {(p.FromHotbar?"hotbar":"playerInv")}:{p.SlotIndex} is empty.");return false;}
        try{using(BeginAuthorityReplay()){slot.grabItem();}}catch(Exception error){log?.LogWarning($"[REPLAY] PlayerGrab grabItem failed: {error.Message}");return false;}
        DarkwoodAdapterRuntime.LogMessage($"[REPLAY] action=PlayerGrab source={(p.FromHotbar?"hotbar":"playerInv")}:{p.SlotIndex} method=InvSlot.grabItem result=success");
        DumpCursor(controller.pickedUpItem);
        return true;
    }
    // Reproduce the committed container operation on the client.
    private bool ReplayHeldToContainer(ActionRequestMessage req, ActionResultMessage result)
    {
        var controller = Singleton<Controller>.Instance;
        if (controller == null || InvItemClass.isNull(controller.pickedUpItem)) return false;
        var id = new EntityId(req.TargetValue, req.TargetPersistent);
        if (!replication.TryGetInventory(id, out var container) || container.slots == null) return false;
        HeldToContainerPayload p; try { p = ReplicationProtocolCodec.DecodeHeldToContainer(req.Payload); } catch (Exception) { return false; }
        if (p.SlotIndex < 0 || p.SlotIndex >= container.slots.Count) return false;
        var slot = container.slots[p.SlotIndex];
        HeldItemStatePayload heldAfter;
        try { heldAfter = ReplicationProtocolCodec.DecodeHeldItemState(result.Payload); } catch (Exception) { heldAfter = default; }
        bool swap = !heldAfter.IsEmpty; // A remaining held item identifies a swap.
        bool replayOk = false;
        try
        {
            using (BeginAuthorityReplay())
            {
                if (swap) { if (slot.invItem != null && !InvItemClass.isNull(slot.invItem)) slot.swapItems(); }
                else slot.placeItem();
            }
            replayOk = true;
        }
        catch (Exception error) { log?.LogWarning($"[RECONCILE] Held item replay failed ({(swap ? "swapItems" : "placeItem")}): {error.Message}"); }
        DarkwoodAdapterRuntime.LogMessage($"[REPLAY] action=HeldToContainer container={id}:{p.SlotIndex} method={(swap ? "InvSlot.swapItems" : "InvSlot.placeItem")} result={(replayOk ? "success" : "failed")}");
        // After a swap the cursor holds the previous slot item.
        if (swap)
        {
            if (controller == null || InvItemClass.isNull(controller.pickedUpItem))
            {
                // Rebuild the cursor from the host result if the native swap left it empty.
                var item = DarkwoodInventoryAdapter.Restore(heldAfter.Type, heldAfter.Durability, heldAfter.Amount, (InvItem.ModifierQuality)heldAfter.Quality, heldAfter.Recipe, heldAfter.Equipment);
                try { var pl = Player.Instance; if (pl != null && pl.Inventory != null && pl.Inventory.slots.Count > 0) item.initialize(pl.Inventory.slots[0]); } catch (Exception) { }
                controller.pickedUpItem = item;
                CreateCursorVisualFallback(item);
            }
        }
        else
        {
            if (controller != null && !InvItemClass.isNull(controller.pickedUpItem))
            {
                DarkwoodAdapterRuntime.LogMessage($"[RECONCILE] action=HeldToContainer replay={(replayOk ? "success" : "failed")} hostHeld=Empty localHeldAfter=Empty");
                ClearHeldItem();
                try { var pl = Player.Instance; if (pl != null) pl.refreshRecipes(); } catch (Exception) { }
            }
        }
        return replayOk;
    }

    // Use the game's inventory icon prefab.
    internal static bool CreateCursorVisualFallback(InvItemClass item)
    {
        if(item==null||InvItemClass.isNull(item)||item.baseClass==null)return false;
        try
        {
            var uiRoot=Singleton<UI>.Instance;
            var root=uiRoot!=null?uiRoot.transform:null;
            if(root==null)return false;
            var go=global::Core.AddPrefab("UI/InvItem", root.position, Quaternion.Euler(90f,0f,0f), root.gameObject, worldSpace:true);
            if(go==null)return false;
            var ui=go.GetComponent<UIInvItem>();
            if(ui==null){UnityEngine.Object.Destroy(go);return false;}
            item.UIInvItem=ui;
            try{ui.initialize();}catch(Exception){}
            // Refresh the icon explicitly when its inventory is closed.
            try
            {
                if (ui.sprite != null && item.baseClass != null && item.baseClass.iconType != null)
                {
                    ui.sprite.SetSprite(item.baseClass.iconType);
                    ui.sprite.Build();
                }
            }
            catch (Exception) { }
            try{item.setUISprite();}catch(Exception){}
            if(item.baseClass.hasAmmo)
            {
                var a=global::Core.AddPrefab("UI/UIItemAmmo", go.transform.position+new Vector3(0f,-30f,0f), Quaternion.Euler(90f,0f,0f), go, worldSpace:true);
                if(a!=null)ui.ammo=a.GetComponent<tk2dTextMesh>();
            }
            if(item.baseClass.stackable)
            {
                var a=global::Core.AddPrefab("UI/UIItemAmount", go.transform.position, Quaternion.Euler(90f,0f,0f), go, worldSpace:true);
                if(a!=null){a.transform.localScale=Vector3.one;a.transform.localPosition=new Vector3(-25f,8f,-1f);ui.amount=a.GetComponent<tk2dTextMesh>();}
            }
            try{ui.refresh(item);}catch(Exception){}
            return true;
        }
        catch(Exception error){DarkwoodAdapterRuntime.LogMessage($"[REPLAY] Failed to create fallback inventory icon: {error.Message}");return false;}
    }

    private bool ReplayPlaceToDestination(ActionRequestMessage req, ActionResultMessage result)
    {
        var controller=Singleton<Controller>.Instance;
        if(controller==null||InvItemClass.isNull(controller.pickedUpItem))return false;
        HeldToInventoryPayload p; try{p=ReplicationProtocolCodec.DecodeHeldToInventory(req.Payload);}catch(Exception){return false;}
        var inv=p.FromHotbar?Player.Instance.Hotbar:Player.Instance.Inventory;
        if(inv==null||p.TargetSlot<0||p.TargetSlot>=inv.slots.Count)return false;
        var slot=inv.slots[p.TargetSlot];
        string localHeldBefore = controller.pickedUpItem.type+" x"+controller.pickedUpItem.amount;
        bool replayOk=false;
        try{using(BeginAuthorityReplay()){slot.placeItem();}replayOk=true;}
        catch(Exception error){log?.LogWarning($"[RECONCILE] placeItem replay failed: {error.Message}");replayOk=false;}
        DarkwoodAdapterRuntime.LogMessage($"[REPLAY] action=HeldToInventory dest={(p.FromHotbar?"hotbar":"playerInv")}:{p.TargetSlot} method=InvSlot.placeItem result={(replayOk?"success":"failed")}");
        // Reconcile inventory after a commit even if the visual replay failed.
        if(result.Payload.Length>0) try { ApplyPlayerInventory(ReplicationProtocolCodec.DecodePlayerInventoryState(result.Payload)); } catch (Exception) { }
        if(controller!=null&&!InvItemClass.isNull(controller.pickedUpItem))
        {
            DarkwoodAdapterRuntime.LogMessage($"[RECONCILE] action=HeldToInventory replay={(replayOk?"success":"failed")} hostHeld=Empty localHeldBefore={localHeldBefore} localHeldAfter=Empty inventoryApplied=True");
            ClearHeldItem();
            try{var pl=Player.Instance;if(pl!=null)pl.refreshRecipes();}catch(Exception){}
        }
        return replayOk;
    }
    private void ReplayDropCursorCleanup()
    {
        var controller=Singleton<Controller>.Instance;
        if(controller==null||InvItemClass.isNull(controller.pickedUpItem))return;
        // Clean up the cursor as the native drop routine does.
        try
        {
            using(BeginAuthorityReplay())
            {
                var item=controller.pickedUpItem;
                if(item!=null&&item.UIInvItem!=null&&item.UIInvItem.transform!=null)try{item.UIInvItem.despawn();}catch(Exception){}
                controller.pickedUpItem=null;
                var player=Player.Instance; if(player!=null)player.refreshRecipes();
            }
            DarkwoodAdapterRuntime.LogMessage("[REPLAY] action=Drop method=spawnDroppedInvItem(cursor-cleanup only) result=success");
        }
        catch(Exception error){DarkwoodAdapterRuntime.LogMessage($"[REPLAY] Failed to clear the cursor after dropping: {error.Message}");}
    }

    // World pickups need a valid cursor slot independent of any open inventory.
    internal static void DumpCursor(InvItemClass item)
    {
        var controller=Singleton<Controller>.Instance;
        var uiObj=item?.UIInvItem;
        var spr=uiObj!=null?uiObj.sprite:null;
        string spriteName="none";
        try{if(spr!=null)spriteName=spr.spriteId.ToString()+"/"+spr.name;}catch(Exception){}
        string amountLabel="none";
        try{if(uiObj!=null&&uiObj.amount!=null)amountLabel=uiObj.amount.text;}catch(Exception){}
        bool activeHierarchy=false,activeSelf=false;string parent="none";string pos="none";
        try{if(uiObj!=null&&uiObj.transform!=null){activeSelf=uiObj.gameObject.activeSelf;activeHierarchy=uiObj.gameObject.activeInHierarchy;parent=uiObj.transform.parent!=null?uiObj.transform.parent.name:"root";pos=uiObj.transform.position.ToString();}}catch(Exception){}
        DarkwoodAdapterRuntime.LogMessage($"[CURSOR] type={(item!=null?item.type:"?")} amount={(item!=null?item.amount:0)} pickedUpItemPresent={(controller!=null&&!InvItemClass.isNull(controller?.pickedUpItem))} uiPresent={(uiObj!=null)} uiGameObjectPresent={(uiObj!=null&&uiObj.gameObject!=null)} uiActiveSelf={activeSelf} uiActiveInHierarchy={activeHierarchy} uiParent={parent} uiPosition={pos} spriteName={spriteName} amountLabel={amountLabel} hostHeldKnown={(controller!=null?Singleton<Controller>.Instance.pickedUpItem!=null:false)}");
    }

    // Destroy the cursor widget and clear the held state.
    internal static void ClearHeldItem()
    {
        var controller=Singleton<Controller>.Instance;
        if(controller!=null&&!InvItemClass.isNull(controller.pickedUpItem))
        {
            var ui=controller.pickedUpItem.UIInvItem;
            if(ui!=null&&ui.transform!=null)try{UnityEngine.Object.Destroy(ui.gameObject);}catch(Exception){}
            controller.pickedUpItem=null;
        }
    }

    private static readonly System.Collections.Generic.Dictionary<int,int> AppliedInventoryRevisions = new System.Collections.Generic.Dictionary<int,int>();
    internal static void ApplyPlayerInventory(PlayerInventoryStatePayload state)
    {
        var player=Player.Instance;if(player?.Inventory==null||player.Hotbar==null)throw new InvalidOperationException("Client inventory unavailable.");
        // Apply only newer revisions for the local player's inventory.
        int selfPeerId = DarkwoodAdapterRuntime.Instance?.clientSession?.PeerId ?? 0;
        if (state.PlayerId != 0 && AppliedInventoryRevisions.TryGetValue(state.PlayerId, out var lastApplied) && state.Revision < lastApplied)
        {
            DarkwoodAdapterRuntime.LogMessage($"[INV-REV] Discarded stale inventory player={state.PlayerId} staleRev={state.Revision} lastApplied={lastApplied}");
            return;
        }
        DarkwoodInventoryAdapter.Apply(player.Inventory,ToDarkwoodSlots(state.Backpack));
        DarkwoodInventoryAdapter.Apply(player.Hotbar,ToDarkwoodSlots(state.Hotbar));
        player.refreshRecipes();
        if (state.PlayerId != 0) AppliedInventoryRevisions[state.PlayerId] = state.Revision;
    }

    private void ApplyGuestProfile(GuestProfileMessage profile)
    {
        var player=Player.Instance;if(player==null)throw new InvalidOperationException("Client player is not ready.");
        player.transform.position=new Vector3(profile.X,profile.Y,profile.Z);
        foreach(var body in player.GetComponentsInChildren<Rigidbody>(true)){body.velocity=Vector3.zero;body.angularVelocity=Vector3.zero;}
        ApplyPlayerInventory(profile.Inventory);
        if(!profile.Downed&&profile.Health>0f)player.setHealth(profile.Health);
        // Report all slots, including empty ones, so the host knows the actual capacity.
        try
        {
            // Report capacity whenever the session is live, including during loading.
            if (clientSession != null)
            {
                var localState = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
                clientSession.Send(ProtocolMessageType.PlayerInventoryState, ReplicationProtocolCodec.Encode(localState));
                log?.LogInfo($"[HELD] Reported inventory layout: {localState.Backpack.Length} backpack slots and {localState.Hotbar.Length} hotbar slots.");
            }
        }
        catch (Exception error) { log?.LogWarning($"Failed to report inventory layout: {error.Message}"); }
        log?.LogInfo($"Applied guest profile: spawn ({profile.X:F1},{profile.Y:F1},{profile.Z:F1}), day {profile.Day}, visit {profile.JoinCount}.");
    }

    public bool ApplyPlayerName(string name,out string error)
    {
        error=string.Empty;name=(name??string.Empty).Trim();
        if(name.Length==0){error="Enter a player name.";return false;}
        if(System.Text.Encoding.UTF8.GetByteCount(name)>64){error="Player names can use up to 64 bytes.";return false;}
        if(playerNameConfig==null){error="Settings are not ready yet.";return false;}
        playerNameConfig.Value=name;playerNameConfig.ConfigFile.Save();
        log?.LogInfo($"Saved player name {name}.");
        return true;
    }

    public string ConfiguredPlayerName => playerNameConfig?.Value ?? string.Empty;

    // Downed players and rescue.

    /// <summary>Called by DarkwoodDownedPatch when the LOCAL player dies while other players are alive.</summary>
}

