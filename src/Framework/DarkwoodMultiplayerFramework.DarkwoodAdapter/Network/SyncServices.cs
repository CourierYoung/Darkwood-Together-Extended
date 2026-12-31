using System;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter.Network;

/// <summary>
/// Relay player poses and actions.
/// </summary>
public static class PlayerSync
{
    /// <summary>Capture and send the local player state on the client tick.</summary>
    public static bool SendPlayerState(DarkwoodAdapterRuntime runtime)
    {
        if (runtime == null) return false;
        runtime.PlayerSyncSendPose();
        return true;
    }
}

/// <summary>
/// Synchronize backpack and hotbar snapshots with their revisions.
/// </summary>
public static class InventorySync
{
    /// <summary>Apply newer snapshots using native inventory creation.</summary>
    public static void ApplySnapshot(PlayerInventoryStatePayload snapshot)
        => DarkwoodAdapterRuntime.ApplyPlayerInventory(snapshot);

    /// <summary>Move a world drop into the player's authoritative inventory.</summary>
    public static bool PickupToInventory(DarkwoodPlayerInventoryShadow shadow, InvItemClass sourceItem)
        => shadow != null && shadow.AddItem(sourceItem);

    /// <summary>Return the revision sent with each authoritative inventory snapshot.</summary>
    public static int NextRevision(DarkwoodPlayerInventoryShadow shadow) => shadow?.Revision ?? 0;
}

/// <summary>
/// Track entity lifetimes and ID bindings.
/// </summary>
public static class EntitySync
{
    public static bool TryGetInventory(DarkwoodAdapterRuntime runtime, EntityId id, out Inventory inventory)
    {
        inventory = null!;
        return runtime != null && runtime.TryGetBoundInventory(id, out inventory);
    }
}

/// <summary>
/// Synchronize typed state for world objects.
/// </summary>
public static class WorldStateSync
{
    /// <summary>Capture and broadcast one affected entity immediately.</summary>
    public static bool BroadcastStateNow(DarkwoodAdapterRuntime runtime, EntityId id)
    {
        if (runtime == null || !runtime.Session.IsHost) return false;
        runtime.BroadcastStateNow(id);
        return true;
    }
}

/// <summary>
/// Relay discrete events such as vaults, animations and story triggers.
/// </summary>
public static class EventSync
{
    /// <summary>Send a completed local action to the host for relay.</summary>
    public static bool SendPlayerAction(DarkwoodAdapterRuntime runtime, string action)
        => runtime != null && runtime.TryRequestPlayerAction(action);

    /// <summary>Forward a received action to the other peers.</summary>
    public static void RelayPlayerAction(DarkwoodAdapterRuntime runtime, int sourcePeer, PlayerActionPayload payload)
        => runtime.RelayPlayerAction(sourcePeer, payload);
}

/// <summary>
/// Send the full registry and world state when a peer joins.
/// </summary>
public static class SnapshotSync
{
    public static bool IsSnapshotComplete(DarkwoodAdapterRuntime runtime) => runtime != null && runtime.SnapshotTransferComplete;
}