using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter.Network;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter.Authority;

/// <summary>
/// Clients handle local player interactions and report their results to the host.
/// </summary>
public static class ClientAuthority
{
    /// <summary>Allow local interactions only when ready and outside remote replay.</summary>
    public static bool CanLocallyExecute(DarkwoodAdapterRuntime runtime)
        => runtime != null && runtime.IsClient && runtime.State == ConnectionState.Ready
           && !runtime.ReplayingAuthoritativeAction;

    /// <summary>Check whether the local player initiated the interaction.</summary>
    public static bool IsLocalPlayerInteraction(Component target)
        => target != null && Player.Instance != null && target.GetComponent<Player>() == Player.Instance;

    /// <summary>Relay the completed action to the other players through the host.</summary>
    public static bool AnnounceLocalAction(DarkwoodAdapterRuntime runtime, string action)
        => EventSync.SendPlayerAction(runtime, action);
}

/// <summary>
/// The host owns world state, shared objects and persistent profiles.
/// </summary>
public static class HostAuthority
{
    public static bool IsHost(DarkwoodAdapterRuntime runtime) => runtime != null && runtime.Session.IsHost;

    /// <summary>Rebuild inventory contents only after the initial profile has been acknowledged.</summary>
    public static bool CommitInventorySnapshot(DarkwoodAdapterRuntime runtime, int peer, PlayerInventoryStatePayload snapshot)
    {
        if (runtime == null || !runtime.Session.IsHost) return false;
        if (!runtime.Players.IsInventoryBootstrapReady(peer)) return false;
        return runtime.Players.RebuildInventory(peer, snapshot);
    }

    /// <summary>Persist the authoritative player profile.</summary>
    public static bool SavePlayerState(DarkwoodAdapterRuntime runtime, int peer)
    {
        if (runtime == null || !runtime.Session.IsHost) return false;
        runtime.Players.PersistGuestProfile(peer);
        return true;
    }

    /// <summary>Broadcast the object's final state immediately.</summary>
    public static bool BroadcastWorldState(DarkwoodAdapterRuntime runtime, EntityId id)
        => WorldStateSync.BroadcastStateNow(runtime, id);
}