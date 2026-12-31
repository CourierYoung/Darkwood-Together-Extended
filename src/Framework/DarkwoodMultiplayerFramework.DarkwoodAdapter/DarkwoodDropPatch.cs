using System;
using HarmonyLib;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Allow local drops and associate the spawned object with the host's reply.
/// </summary>
[HarmonyPatch(typeof(Player), "spawnDroppedInvItem")]
internal static class DarkwoodDropPatch
{
    private static bool Prefix(InvItemClass _item)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsMultiplayerActive || runtime.State != ConnectionState.Ready)
            return true;
        if (InvItemClass.isNull(_item))
            return true;
        // The host handles its own drops. Guests report drops after the native call.
        return true;
    }

    // Use the native return value to identify the new drop.
    private static void Postfix(InvItemClass _item, Transform __result)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || runtime.State != ConnectionState.Ready || InvItemClass.isNull(_item)) return;
        if (runtime.IsHost)
        {
            // Register and broadcast host drops immediately. Skip items already registered by the scanner.
            if (__result == null)
            {
                DarkwoodAdapterRuntime.LogMessage($"[DROP-HOST] spawnDroppedInvItem returned null for type={_item.type} x{_item.amount}.");
                return;
            }
            var hostInv = __result.GetComponent<Inventory>();
            if (hostInv == null || hostInv.slots == null || hostInv.slots.Count == 0 || InvItemClass.isNull(hostInv.slots[0].invItem))
            {
                DarkwoodAdapterRuntime.LogMessage($"[DROP-HOST] Drop has no valid inventory. Skipping type={_item.type}.");
                return;
            }
            try
            {
                if (!runtime.replication.TryGetId(hostInv, out _))
                {
                    var initialState = ReplicationProtocolCodec.Encode(runtime.replication.CaptureInventoryState(hostInv, 0));
                    var rid = runtime.RuntimeEntities.RegisterAndBroadcastDroppedItem(hostInv, hostInv.transform.position, hostInv.transform.rotation, initialState);
                    DarkwoodAdapterRuntime.LogMessage($"[DROP-HOST] Registered and broadcast type={_item.type} slot0={hostInv.slots[0].invItem.type} x{hostInv.slots[0].invItem.amount} rid=0x{rid:X8} peers={runtime.ReadyPeersSnapshot.Length}");
                }
                else
                {
                    DarkwoodAdapterRuntime.LogMessage($"[DROP-HOST] Drop already registered. Skipping type={_item.type}.");
                }
            }
            catch (Exception error) { runtime.log?.LogWarning($"[DROP] Immediate host registration failed: {error.Message}"); }
            return;
        }
        var player = Player.Instance;
        if (player == null || __result == null) return;
        var inv = __result.GetComponent<Inventory>();
        if (inv == null || inv.slots == null || inv.slots.Count == 0 || InvItemClass.isNull(inv.slots[0].invItem))
        {
            DarkwoodAdapterRuntime.LogMessage("[DROP] Drop result has no inventory. Skipping DropCommit.");
            return;
        }
        if (inv.slots[0].invItem.type != _item.type)
        {
            DarkwoodAdapterRuntime.LogMessage($"[DROP] Drop result type mismatch ({inv.slots[0].invItem.type} vs {_item.type}). Skipping DropCommit.");
            return;
        }
        runtime.SubmitDropCommit(inv, _item, player);
    }

    /// <summary>Find a newly spawned, unregistered local drop of the same type near the player.</summary>
    internal static bool TryCaptureSpawnedDropped(InvItemClass _item, Player player, out Inventory captured)
    {
        captured = null;
        if (InvItemClass.isNull(_item) || player == null) return false;
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null) return false;
        var origin = player._transform.position;
        try
        {
            foreach (var itemObj in UnityEngine.Object.FindObjectsOfType<Item>(false))
            {
                if (itemObj == null || !itemObj.isDroppedItem) continue;
                if (runtime.replication.TryGetId(itemObj, out _)) continue;
                var inv = DarkwoodDroppedItemAccessor.GetInventory(itemObj);
                if (inv == null || inv.slots == null || inv.slots.Count == 0 || InvItemClass.isNull(inv.slots[0].invItem)) continue;
                if (inv.slots[0].invItem.type != _item.type) continue;
                if (Vector3.Distance(itemObj.transform.position, origin) > 12f) continue; // Allow for thrown items travelling farther.
                captured = inv; return true;
            }
        }
        catch (Exception) { }
        return false;
    }

    internal static DropItemPayload BuildPayload(InvItemClass item)
    {
        var player = Player.Instance;
        var runtime = DarkwoodAdapterRuntime.Instance;
        var controller = Singleton<Controller>.Instance;
        var cursorMatch = controller != null && !InvItemClass.isNull(controller.pickedUpItem) && ReferenceEquals(controller.pickedUpItem, item);
        if (cursorMatch)
        {
            var pos0 = player != null ? player._transform.position : Vector3.zero;
            var rot0 = player != null ? player._transform.rotation : Quaternion.identity;
            DarkwoodAdapterRuntime.LogMessage($"[HELD] drop-resolve: cursorMatch=yes slotPresent={(item.slot != null ? "yes" : "no")} slotInventoryType={(item.slot?.inventory != null ? item.slot.inventory.invType.ToString() : "none")} ownership=CursorOwned finalOrigin=HeldItem");
            return new DropItemPayload(false, -1, Math.Max(1, item.amount), pos0.x, pos0.y, pos0.z, rot0.x, rot0.y, rot0.z, rot0.w, DropOriginWire.HeldItem);
        }
        var slot = item.slot;
        var fromHotbar = false;
        var slotIndex = -1;
        var origin = DropOriginWire.PlayerSlot;
        ulong containerValue = 0;
        var containerPersistent = false;
        if (slot != null && slot.inventory != null)
        {
            var invType = slot.inventory.invType;
            if (invType == Inventory.InvType.hotbar || invType == Inventory.InvType.playerInv)
            {
                fromHotbar = invType == Inventory.InvType.hotbar;
                slotIndex = slot.inventory.slots.IndexOf(slot);
                origin = DropOriginWire.PlayerSlot;
            }
            else
            {
                containerValue = 0;
                slotIndex = -1;
                origin = DropOriginWire.PlayerSlot;
            }
        }
        var pos = player != null ? player._transform.position : Vector3.zero;
        var rot = player != null ? player._transform.rotation : Quaternion.identity;
        return new DropItemPayload(fromHotbar, slotIndex, Math.Max(1, item.amount), pos.x, pos.y, pos.z, rot.x, rot.y, rot.z, rot.w, origin, containerValue, containerPersistent);
    }
}

