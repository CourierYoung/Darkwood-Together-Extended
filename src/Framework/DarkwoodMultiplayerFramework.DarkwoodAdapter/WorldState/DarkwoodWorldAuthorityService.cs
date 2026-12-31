using System;
using System.Linq;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// The host validates and commits world drops and pickups.
/// Peer zero uses the local inventory. Remote peers use the host's mirror.
/// </summary>
public sealed class DarkwoodWorldAuthorityService
{
    private readonly IMultiplayerRuntimeHost runtime;
    private readonly DarkwoodRuntimeEntityService runtimeEntities;

    internal DarkwoodWorldAuthorityService(IMultiplayerRuntimeHost runtime, DarkwoodRuntimeEntityService runtimeEntities)
    {
        this.runtime = runtime;
        this.runtimeEntities = runtimeEntities;
    }

    /// <summary>
    /// Return the updated inventory when a host drop succeeds.
    /// </summary>
    public ActionResultMessage? DropItem(int peer, DropItemPayload payload, ActionRequestMessage request, Action<int, ActionRequestMessage, string, ulong> reject)
    {
        InvItemClass item;
        Inventory? sourceContainer = null;
        var originContainer = default(EntityId);
        HeldItemStatePayload? resolvedHeld = null;
        if (payload.Origin == DropOriginWire.HeldItem)
        {
            if (peer == 0)
            {
                // Read the host's held item from the native cursor.
                var controller = Singleton<Controller>.Instance;
                if (controller == null || InvItemClass.isNull(controller.pickedUpItem)) { reject(peer, request, "NOT_HOLDING", 0); return null; }
                item = new InvItemClass(controller.pickedUpItem);
                if (payload.Amount > item.amount) { reject(peer, request, "INSUFFICIENT_AMOUNT", 0); return null; }
                item.amount = Math.Max(1, payload.Amount);
                resolvedHeld = new HeldItemStatePayload(item.type, item.amount, item.durability, (int)item.modifierQuality, item.isRecipe, DarkwoodInventoryAdapter.Equipment(item));
            }
            else
            {
                // Resolve the guest's held item now and deduct only at commit time.
                if (!runtime.TryGetHeldItem(peer, out var held) || held.IsEmpty) { reject(peer, request, "NOT_HOLDING", 0); return null; }
                var take = Math.Max(1, Math.Min(payload.Amount, held.Amount));
                item = DarkwoodInventoryAdapter.Restore(held.Type, held.Durability, take, (InvItem.ModifierQuality)held.Quality, held.Recipe, held.Equipment);
                resolvedHeld = held;
            }
        }
        else if (payload.Origin == DropOriginWire.SharedContainer)
        {
            // Items held from a shared container come out of that container alone.
            if (payload.ContainerValue == 0) { reject(peer, request, "CONTAINER_NOT_FOUND", 0); return null; }
            originContainer = new EntityId(payload.ContainerValue, payload.ContainerPersistent);
            if (!runtime.Replication.TryGetInventory(originContainer, out sourceContainer)) { reject(peer, request, "CONTAINER_NOT_FOUND", 0); return null; }
            if (payload.SlotIndex < 0 || payload.SlotIndex >= sourceContainer.slots.Count) { reject(peer, request, "SLOT_OUT_OF_RANGE", 0); return null; }
            var sourceSlot = sourceContainer.slots[payload.SlotIndex];
            if (sourceSlot == null || InvItemClass.isNull(sourceSlot.invItem)) { reject(peer, request, "SLOT_EMPTY", 0); return null; }
            if (sourceSlot.invItem.amount < payload.Amount) { reject(peer, request, "INSUFFICIENT_AMOUNT", 0); return null; }
            item = new InvItemClass(sourceSlot.invItem);
            item.amount = payload.Amount; // Limit the transfer to the requested quantity.
        }
        else if (peer == 0)
        {
            // Read the host player's slot before committing the deduction.
            var player = Player.Instance;
            if (player?.Inventory == null || player.Hotbar == null) { reject(peer, request, "PLAYER_INVENTORY_MISSING", 0); return null; }
            var slots = payload.FromHotbar ? player.Hotbar.slots : player.Inventory.slots;
            if (payload.SlotIndex < 0 || payload.SlotIndex >= slots.Count) { reject(peer, request, "SLOT_OUT_OF_RANGE", 0); return null; }
            var slot = slots[payload.SlotIndex];
            if (slot == null || InvItemClass.isNull(slot.invItem)) { reject(peer, request, "PLAYER_SLOT_EMPTY", 0); return null; }
            item = new InvItemClass(slot.invItem);
            if (item.amount < payload.Amount) { reject(peer, request, "INSUFFICIENT_AMOUNT", 0); return null; }
        }
        else
        {
            // Use the host mirror for guest item properties.
            if (!runtime.Players.TryGetInventory(peer, out var shadow)) { reject(peer, request, "PLAYER_INVENTORY_MISSING", 0); return null; }
            if (!shadow.TryPeek(payload.FromHotbar, payload.SlotIndex, payload.Amount, out var source)) { reject(peer, request, "PLAYER_SLOT_EMPTY", 0); return null; }
            item = DarkwoodInventoryAdapter.Restore(source.Type, source.Durability, source.Amount, (InvItem.ModifierQuality)source.Quality, source.Recipe, source.Equipment);
        }

        var position = new Vector3(payload.X, payload.Y, payload.Z);
        var rotation = new Quaternion(payload.Qx, payload.Qy, payload.Qz, payload.Qw);

        // Create and register the drop before deducting inventory to avoid item loss.
        var dropped = CreateDroppedItem(item, position, rotation);
        if (dropped == null) { reject(peer, request, "DROP_CREATE_FAILED", 0); return null; }

        var runtimeId = runtimeEntities.RegisterAndBroadcastDroppedItem(dropped, position, rotation, ReplicationProtocolCodec.Encode(runtime.Replication.CaptureInventoryState(dropped, 0)));
        if (runtimeId == 0)
        {
            UnityEngine.Object.Destroy(dropped.gameObject);
            reject(peer, request, "DROP_ID_ALLOC_FAILED", 0);
            return null;
        }

        // Commit against exactly one source.
        if (payload.Origin == DropOriginWire.HeldItem)
        {
            // Deduct only from the host cursor or the guest's held item.
            if (peer == 0)
            {
                var controller = Singleton<Controller>.Instance;
                if (controller != null && !InvItemClass.isNull(controller.pickedUpItem))
                {
                    var ui = controller.pickedUpItem.UIInvItem;
                    if (ui != null && ui.transform != null) try { ui.despawn(); } catch (Exception) { }
                    controller.pickedUpItem = null;
                }
            }
            else if (resolvedHeld.HasValue)
            {
                var held = resolvedHeld.Value;
                var take = Math.Max(1, Math.Min(payload.Amount, held.Amount));
                if (held.Amount <= take) runtime.SetHeldItem(peer, null);
                else runtime.SetHeldItem(peer, new HeldItemStatePayload(held.Type, held.Amount - take, held.Durability, held.Quality, held.Recipe, held.Equipment));
            }
        }
        else if (payload.Origin == DropOriginWire.SharedContainer)
        {
            var sourceSlot = sourceContainer!.slots[payload.SlotIndex];
            sourceSlot.invItem.amount -= payload.Amount;
            if (sourceSlot.invItem.amount <= 0) sourceSlot.removeItem();
            sourceSlot.inventory?.refreshItems();
        }
        else if (peer == 0)
        {
            var player = Player.Instance;
            var slots = payload.FromHotbar ? player.Hotbar.slots : player.Inventory.slots;
            var slot = slots[payload.SlotIndex];
            slot.invItem.amount -= payload.Amount;
            if (slot.invItem.amount <= 0) slot.removeItem();
            slot.inventory?.refreshItems();
        }
        else
        {
            // Only player-slot drops debit the inventory mirror.
            if (payload.Origin != DropOriginWire.PlayerSlot)
            {
                UnityEngine.Object.Destroy(dropped.gameObject);
                runtimeEntities.BroadcastDespawn(runtimeId, RuntimeEntityDespawnReason.Destroyed);
                reject(peer, request, "UNRESOLVED_SOURCE", 0);
                return null;
            }
            if (!runtime.Players.TryGetInventory(peer, out var shadow) || !shadow.Remove(payload.FromHotbar, payload.SlotIndex, payload.Amount))
            {
                UnityEngine.Object.Destroy(dropped.gameObject);
                runtimeEntities.BroadcastDespawn(runtimeId, RuntimeEntityDespawnReason.Destroyed);
                reject(peer, request, "INSUFFICIENT_AMOUNT", 0);
                return null;
            }
        }
        runtime.LogInfo($"Drop accepted: peer {peer}, {item.type} x{payload.Amount}, origin {payload.Origin}, slot {payload.SlotIndex}, runtime id {runtimeId}.");

        if (payload.Origin == DropOriginWire.SharedContainer)
        {
            // Broadcast the changed container. The player's inventory has not changed.
            try
            {
                var containerState = runtime.Replication.CaptureAuthoritativeInventory(originContainer);
                runtime.BroadcastInventory(containerState);
            }
            catch (Exception error) { runtime.LogWarning($"Container broadcast failed after drop: {error.Message}"); }
            return new ActionResultMessage(request.RequestId, request.Kind, runtimeId, false, 1, Array.Empty<byte>());
        }
        if (peer == 0)
        {
            // Broadcast the host player's new inventory to all guests.
            var hostState = CaptureLocalPlayerInventory();
            var payloadBytes = ReplicationProtocolCodec.Encode(hostState);
            foreach (var readyPeer in runtime.ReadyPeers.ToArray())
                runtime.Queue(readyPeer, ProtocolMessageType.PlayerInventoryState, payloadBytes);
            return new ActionResultMessage(request.RequestId, request.Kind, runtimeId, false, 1, payloadBytes);
        }
        else
        {
            if (!runtime.Players.TryGetInventory(peer, out var shadow)) return null;
            return new ActionResultMessage(request.RequestId, request.Kind, runtimeId, false, 1, ReplicationProtocolCodec.Encode(shadow.CaptureState()));
        }
    }

    /// <summary>Create a native dropped item and populate its first slot.</summary>
    private Inventory CreateDroppedItem(InvItemClass item, Vector3 position, Quaternion rotation)
    {
        try
        {
            var yaw = rotation.eulerAngles.y;
            var groundPos = global::Core.getYPos(position, PosType.items1);
            var go = global::Core.AddPrefab("Items/DroppedItem", groundPos, Quaternion.Euler(90f, yaw, 0f), global::Core.ItemContainer);
            if (go == null) return null;
            var dropped = go.GetComponent<Inventory>();
            if (dropped == null || dropped.slots == null || dropped.slots.Count == 0) { UnityEngine.Object.Destroy(go); return null; }
            var slot = dropped.slots[0];
            slot.inventory = dropped;
            slot.createItem(new InvItemClass(item));
            global::Core.addToSaveable(go, true);
            if (Singleton<WorldGrid>.Instance != null) Singleton<WorldGrid>.Instance.registerToNode(go);
            // Match the initialization order used by Player.spawnDroppedInvItem.
            try { var rb = go.GetComponent<Rigidbody>(); if (rb != null) rb.velocity = Quaternion.Euler(0f, UnityEngine.Random.Range(-40f, 40f), 0f) * Vector3.up * UnityEngine.Random.Range(50f, 100f); } catch (Exception) { }
            return dropped;
        }
        catch (Exception error)
        {
            runtime.LogWarning($"Failed to create drop ({item.type}): {error.Message}");
            return null;
        }
    }

    // Create the actual host drop when committing a guest request.
    internal Inventory CreateDroppedItemFromState(string itemType, int amount, float durability, int quality, bool recipe, Vector3 position, Quaternion rotation, EquipmentState equipment = default)
    {
        if (string.IsNullOrEmpty(itemType) || amount <= 0) return null;
        GameObject? created = null;
        try
        {
            var yaw = rotation.eulerAngles.y;
            var groundPos = global::Core.getYPos(position, PosType.items1);
            var go = created = global::Core.AddPrefab("Items/DroppedItem", groundPos, Quaternion.Euler(90f, yaw, 0f), global::Core.ItemContainer);
            if (go == null) return null;
            var dropped = go.GetComponent<Inventory>();
            if (dropped == null || dropped.slots == null) { UnityEngine.Object.Destroy(go); return null; }
            if (dropped.slots.Count == 0) dropped.addSlot();
            var slot = dropped.slots[0];
            slot.inventory = dropped;
            slot.createItem(DarkwoodInventoryAdapter.Restore(itemType, durability, amount, (InvItem.ModifierQuality)quality, recipe, equipment));
            global::Core.addToSaveable(go, true);
            if (Singleton<WorldGrid>.Instance != null) Singleton<WorldGrid>.Instance.registerToNode(go);
            try { var rb = go.GetComponent<Rigidbody>(); if (rb != null) rb.velocity = Quaternion.Euler(0f, UnityEngine.Random.Range(-40f, 40f), 0f) * Vector3.up * UnityEngine.Random.Range(50f, 100f); } catch (Exception) { }
            return dropped;
        }
        catch (Exception error)
        {
            if (created != null) UnityEngine.Object.Destroy(created);
            runtime.LogWarning($"Failed to create drop for DropCommit {itemType}: {error.Message}");
            return null;
        }
    }

    /// <summary>Capture all slots from the local player's current inventory.</summary>
    internal static PlayerInventoryStatePayload CaptureLocalPlayerInventory()
    {
        var player = Player.Instance;
        if (player?.Inventory == null || player.Hotbar == null) throw new InvalidOperationException("Player inventory unavailable.");
        return new PlayerInventoryStatePayload(
            ToWire(player.Inventory.slots),
            ToWire(player.Hotbar.slots));
    }

    /// <summary>Capture a container after the guest's native interaction for the host to apply.</summary>
    internal static InventoryStateMessage CaptureInventorySnapshot(Inventory inventory, EntityId id)
    {
        var t = inventory != null ? inventory.transform : null;
        var pos = t != null ? t.position : Vector3.zero;
        return new InventoryStateMessage(
            id.Value, id.IsPersistent, 0,
            inventory != null ? inventory.name ?? string.Empty : string.Empty,
            pos.x, pos.y, pos.z,
            inventory != null ? (int)inventory.invType : 0,
            inventory != null ? ToWire(inventory.slots) : Array.Empty<InventorySlotWire>());
    }


    private static InventorySlotWire[] ToWire(System.Collections.Generic.List<InvSlot> slots)
    {
        var result = new InventorySlotWire[slots.Count];
        for (var i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (InvItemClass.isNull(s.invItem)) { result[i] = new InventorySlotWire(string.Empty, 0, 0f, 0, false); continue; }
            result[i] = new InventorySlotWire(s.invItem.type, s.invItem.amount, s.invItem.durability, (int)s.invItem.modifierQuality, s.invItem.isRecipe, DarkwoodInventoryAdapter.Equipment(s.invItem));
        }
        return result;
    }
}
