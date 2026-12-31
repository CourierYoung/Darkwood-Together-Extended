using System;
using System.Collections.Generic;
using System.Reflection;
using DarkwoodMultiplayerFramework.Core;
using HarmonyLib;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Guests take and place items locally, then report the new container contents to the host.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodContainerTakePatch
{
    internal const string Mode = "TrustModeSharedContainers";

    /// <summary>Pending withdrawals used to undo a conflicting update.</summary>
    internal readonly struct PendingTake
    {
        public PendingTake(EntityId container,string type,int amount){Container=container;Type=type;Amount=amount;}
        public EntityId Container {get;} public string Type {get;} public int Amount {get;}
    }
    private static readonly List<PendingTake> pendingTakes = new List<PendingTake>();
    private static readonly object pendingLock = new object();

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.transferItemToPlayer), Type.EmptyTypes);
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.transferItemAllToPlayer), Type.EmptyTypes);
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.transferItemTo), new[] { typeof(Inventory) });
    }

    private static bool Prefix(InvSlot __instance, out PendingTake __state)
    {
        // Snapshot the slot before a withdrawal and check whether it was emptied.
        var item = __instance?.invItem;
        var inventory = __instance?.inventory;
        var containerId = default(EntityId);
        if (inventory != null)
        {
            var runtime = DarkwoodAdapterRuntime.Instance;
            if (runtime != null) runtime.TryGetEntityId(inventory, out containerId);
        }
        __state = item != null && !string.IsNullOrEmpty(item.type)
            ? new PendingTake(containerId, item.type, Math.Max(1, __instance.itemAmount))
            : default;

        // Let the game handle the transfer before reporting both inventories.
        var runtime2 = DarkwoodAdapterRuntime.Instance;
        if (runtime2 == null || runtime2.State != ConnectionState.Ready || !runtime2.IsMultiplayerActive) return true;
        return true; // Mark changed slots after the native operation.
    }

    private static void Postfix(InvSlot __instance, PendingTake __state)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || runtime.State != ConnectionState.Ready) return;
        if (runtime.IsClient)
        {
            // Either inventory may have changed. Batch the updates.
            runtime.MarkContainerOrInventoryChangedEx(__instance?.inventory);
        }
        else if (runtime.IsHost && __instance?.inventory != null && DarkwoodEntityStateAdapter.IsShared(__instance.inventory))
        {
            if (runtime.TryGetEntityId(__instance.inventory, out var id))
            {
                try { runtime.BroadcastInventory(runtime.CaptureAuthoritativeInventoryForHost(id)); }
                catch { /* Container already destroyed. */ }
            }
        }
    }

    /// <summary>Drain pending withdrawals for this container to compensate for a conflict.</summary>
    internal static List<(string Type,int Amount)> DrainPendingTakes(EntityId container)
    {
        lock (pendingLock)
        {
            var taken = new List<(string,int)>();
            for (var i = pendingTakes.Count - 1; i >= 0; i--)
            {
                if (!pendingTakes[i].Container.Equals(container)) continue;
                taken.Add((pendingTakes[i].Type, pendingTakes[i].Amount));
                pendingTakes.RemoveAt(i);
            }
            return taken;
        }
    }

    /// <summary>Discard pending withdrawals after host confirmation.</summary>
    internal static void ClearPendingTakes(EntityId container)
    {
        lock (pendingLock) pendingTakes.RemoveAll(t => t.Container.Equals(container));
    }

    private static void PostfixReport(InvSlot __instance)
    {
    }

    internal static void ReportIfShared(Inventory? inventory)
    {
        if (inventory == null) return;
        if (inventory.invType != Inventory.InvType.itemInv && inventory.invType != Inventory.InvType.deathDrop) return;
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || runtime.State != ConnectionState.Ready) return;
        if (runtime.IsHost) runtime.NotifyHostContainerChanged(inventory);
    }
}

/// <summary>Player-to-container transfers run locally and report the container state.</summary>
[HarmonyPatch]
internal static class DarkwoodContainerPutPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.transferItemTo), new[] { typeof(Inventory) });
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.transferItemAllTo), new[] { typeof(Inventory) });
    }

    private static bool Prefix(InvSlot __instance, Inventory _destInv)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || runtime.State != ConnectionState.Ready || !runtime.IsMultiplayerActive) return true;
        return true; // Allow native handling and mark changes afterward.
    }

    private static void Postfix(Inventory _destInv)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime != null && runtime.IsClient) runtime.MarkContainerOrInventoryChangedEx(_destInv);
        else DarkwoodContainerTakePatch.ReportIfShared(_destInv);
    }
}

/// <summary>Handle grabbing a shared stack onto the cursor.</summary>
[HarmonyPatch]
internal static class DarkwoodContainerGrabPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.grabItem), Type.EmptyTypes);
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.controllerPickUpItem), Type.EmptyTypes);
    }

    private static bool Prefix(InvSlot __instance)
        {
            // The native cursor stays local. Report the resulting inventory changes.
            return true;
        }

        private static void Postfix(InvSlot __instance)
        {
            var runtime = DarkwoodAdapterRuntime.Instance;
            if (runtime != null && runtime.IsClient)
                runtime.MarkContainerOrInventoryChangedEx(__instance?.inventory);
            else
                DarkwoodContainerTakePatch.ReportIfShared(__instance?.inventory);
        }
    }

/// <summary>
/// Apply drag and drop locally before reporting the changes.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodContainerDragDestinationPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.placeItem), new[] { typeof(bool) });
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.controllerPlaceItem), new[] { typeof(bool) });
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.addToItem), new[] { typeof(int) });
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.addToItem), new[] { typeof(InvItemClass) });
        yield return AccessTools.Method(typeof(InvSlot), nameof(InvSlot.swapItems), Type.EmptyTypes);
    }

    private static bool Prefix(InvSlot __instance, MethodBase __originalMethod, out Inventory? __state)
    {
        // Remember the source so a move can update both containers.
        var picked = Singleton<Controller>.Instance?.pickedUpItem;
        __state = picked?.slot?.inventory;
        // A remote update can populate the destination between hover and click.
        // Vanilla placeItem writes unconditionally and orphans the previous icon.
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime != null && runtime.IsPartyLocation && picked != null && !InvItemClass.isNull(picked))
        {
            var dest = __instance.invItem;
            var op = __originalMethod.Name;
            if (op == nameof(InvSlot.placeItem) || op == nameof(InvSlot.controllerPlaceItem))
                return InvItemClass.isNull(dest) || ReferenceEquals(dest, picked);
            if (op == nameof(InvSlot.addToItem))
                return !InvItemClass.isNull(dest) && dest.type == picked.type && dest.isRecipe == picked.isRecipe &&
                    dest.modifierQuality == picked.modifierQuality;
            if (op == nameof(InvSlot.swapItems) && picked.slot != null)
                return !InvItemClass.isNull(dest) && (InvItemClass.isNull(picked.slot.invItem) ||
                    ReferenceEquals(picked.slot.invItem, picked));
        }
        // Report both inventories after the native placement or swap.
        return true;
    }

    private static void Postfix(InvSlot __instance, Inventory? __state)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || runtime.State != DarkwoodMultiplayerFramework.Core.ConnectionState.Ready) return;
        if (__instance?.inventory != null) runtime.MarkContainerOrInventoryChangedEx(__instance.inventory);
        if (__state != null && !ReferenceEquals(__state, __instance?.inventory)) runtime.MarkContainerOrInventoryChangedEx(__state);
    }
}
