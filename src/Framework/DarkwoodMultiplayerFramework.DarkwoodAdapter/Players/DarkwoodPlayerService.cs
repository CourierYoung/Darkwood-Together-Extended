using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Manage remote poses, guest profiles and the host's inventory mirrors.
/// </summary>
public sealed class DarkwoodPlayerService
{
    private readonly DarkwoodAdapterRuntime runtime;

    private readonly Dictionary<int, Vector3> remotePositions = new Dictionary<int, Vector3>();
    private readonly Dictionary<int, DarkwoodPlayerInventoryShadow> remoteInventories = new Dictionary<int, DarkwoodPlayerInventoryShadow>();
    private readonly Dictionary<int, string> peerGuestKeys = new Dictionary<int, string>();
    private readonly Dictionary<int, GuestProfileRecord> peerGuestRecords = new Dictionary<int, GuestProfileRecord>();
    // Wait for profile acknowledgement before accepting inventory contents.
    private readonly HashSet<int> inventoryBootstrapReady = new HashSet<int>();

    public DarkwoodRemotePlayers RemotePlayers { get; }
    private DarkwoodGuestProfiles? guestProfiles;

    public DarkwoodPlayerService(DarkwoodAdapterRuntime runtime, DarkwoodRemotePlayers remotePlayers)
    {
        this.runtime = runtime;
        RemotePlayers = remotePlayers;
    }

    public void AttachGuestProfiles(DarkwoodGuestProfiles profiles) => guestProfiles = profiles;

    /// <summary>Resolve a joining player's profile, inventory and spawn position.</summary>
    public GuestProfileRecord ResolveGuestProfile(int peer, string? guestKey, int day, Vector3 hostPosition, out Vector3 spawn)
    {
        var key = NormalizeGuestKey(guestKey);
        var record = new GuestProfileRecord(key, day, 1, 0f, 0f, 0f, Array.Empty<InventorySlotWire>(), Array.Empty<InventorySlotWire>(), DateTime.UtcNow.Ticks);
        spawn = hostPosition;
        if (guestProfiles != null) record = guestProfiles.Resolve(runtime.HostSaveToken(), key, day, hostPosition, out spawn);
        // A guest loading a save inside a room must not be moved back to the
        // chapter spawn while the game still regards the room as active.
        spawn = Singleton<Dreams>.Instance?.dreaming == true ||
                Singleton<OutsideLocations>.Instance?.playerInOutsideLocation == true
            ? hostPosition : runtime.DefaultSpawnPoint();
        var shadow = DarkwoodPlayerInventoryShadow.FromRecord(record, message => runtime.log?.LogWarning(message));
        if (record.JoinCount == 1) shadow.AddStarterKit(guestProfiles?.KitForDay(day), message => runtime.log?.LogWarning(message));
        remoteInventories[peer] = shadow;
        peerGuestRecords[peer] = record;
        peerGuestKeys[peer] = key;
        runtime.log?.LogInfo($"Peer {peer} guest profile resolved, day {record.Day}, join {record.JoinCount}, spawn ({spawn.x:F1},{spawn.y:F1},{spawn.z:F1}).");
        return record;
    }

    private readonly HashSet<int> temporaryInventories = new();

    internal bool InTemporaryInventory(int peer) => temporaryInventories.Contains(peer);

    internal void BeginDream(int peer)
    {
        if (temporaryInventories.Contains(peer)) return;
        PersistGuestProfile(peer);
        temporaryInventories.Add(peer);
    }

    internal void FinishDream(int peer)
    {
        if (temporaryInventories.Remove(peer)) PersistGuestProfile(peer);
    }

    public void PersistGuestProfile(int peer)
    {
        if (guestProfiles == null || temporaryInventories.Contains(peer)) return;
        if (!peerGuestKeys.TryGetValue(peer, out var key) || !peerGuestRecords.TryGetValue(peer, out var record) || !remoteInventories.TryGetValue(peer, out var shadow)) return;
        var position = remotePositions.TryGetValue(peer, out var pose) ? pose : new Vector3(record.X, record.Y, record.Z);
        var state = shadow.CaptureState();
        var updated = new GuestProfileRecord(record.GuestKey, record.Day, record.JoinCount, position.x, position.y, position.z, state.Backpack, state.Hotbar, DateTime.UtcNow.Ticks);
        guestProfiles.Save(runtime.HostSaveToken(), updated);
    }

    /// <summary>Restore the guest's spawn, inventory and health.</summary>
    public void ApplyGuestProfile(GuestProfileMessage profile)
    {
        var player = Player.Instance;
        if (player == null) throw new InvalidOperationException("Client player is not ready.");
        player.transform.position = new Vector3(profile.X, profile.Y, profile.Z);
        foreach (var body in player.GetComponentsInChildren<Rigidbody>(true)) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; }
        DarkwoodAdapterRuntime.ApplyPlayerInventory(profile.Inventory);
        if (!profile.Downed && profile.Health > 0f) player.setHealth(profile.Health);
        runtime.log?.LogInfo($"Applied guest profile: spawn ({profile.X:F1},{profile.Y:F1},{profile.Z:F1}), day {profile.Day}, visit {profile.JoinCount}.");
    }

    internal static string NormalizeGuestKey(string? value)
    {
        var key = (value ?? string.Empty).Trim();
        if (key.Length == 0) return "player";
        while (System.Text.Encoding.UTF8.GetByteCount(key) > 64 && key.Length > 1) key = key.Substring(0, key.Length - 1);
        return key;
    }

    // Access player state through the service.
    public IEnumerable<int> ConnectedPeers => remoteInventories.Keys;
    public bool TryGetRemotePosition(int peer, out Vector3 position) => remotePositions.TryGetValue(peer, out position);
    public void UpdateRemotePosition(int peer, Vector3 position) => remotePositions[peer] = position;
    public bool RemoveRemotePosition(int peer) => remotePositions.Remove(peer);

    internal bool TryGetInventory(int peer, out DarkwoodPlayerInventoryShadow inventory) => remoteInventories.TryGetValue(peer, out inventory!);
    internal void SetInventory(int peer, DarkwoodPlayerInventoryShadow inventory) => remoteInventories[peer] = inventory;
    public bool RemoveInventory(int peer) => remoteInventories.Remove(peer);

    /// <summary>Reconcile the mirror from the client's actual inventory after bootstrap.</summary>
    public bool RebuildInventory(int peer, PlayerInventoryStatePayload state)
    {
        if (!remoteInventories.TryGetValue(peer, out var shadow)) return false;
        shadow.Rebuild(state.Backpack, state.Hotbar, message => runtime.log?.LogWarning(message));
        runtime.log?.LogInfo($"[INV-BOOTSTRAP] Peer {peer} inventory rebuilt from client report (gate open): {state.Backpack.Length} backpack slots, {state.Hotbar.Length} hotbar slots.");
        return true;
    }

    /// <summary>Accept only slot counts until the initial inventory is acknowledged.</summary>
    public bool RebuildInventoryTopologyOnly(int peer, PlayerInventoryStatePayload state)
    {
        if (!remoteInventories.TryGetValue(peer, out var shadow)) return false;
        shadow.RefreshTopology(state.Backpack?.Length ?? 0, state.Hotbar?.Length ?? 0);
        return true;
    }

    /// <summary>Read the committed layout from inventory and pickup messages.</summary>
    public void RebuildInventoryFromSnapshot(int peer, InventorySlotWire[] backpack, InventorySlotWire[] hotbar, int revision)
    {
        if (!remoteInventories.TryGetValue(peer, out var shadow)) { EnsureRemoteInventory(peer).Rebuild(backpack, hotbar, m => runtime.log?.LogWarning(m)); return; }
        shadow.Rebuild(backpack, hotbar, m => runtime.log?.LogWarning(m));
        shadow.Revision = revision;
    }

    /// <summary>Update the mirror only for increasing revisions.</summary>
    public void ApplyInventoryCommitToShadow(int peer, int revision, InventorySlotWire[]? containerSlots)
    {
        if (peer <= 0) return;
        if (!remoteInventories.TryGetValue(peer, out var shadow)) shadow = EnsureRemoteInventory(peer);
        if (revision > shadow.Revision) shadow.Revision = revision;
    }

    private DarkwoodPlayerInventoryShadow EnsureRemoteInventory(int peer)
    {
        if (remoteInventories.TryGetValue(peer, out var existing)) return existing;
        var inv = new DarkwoodPlayerInventoryShadow();
        remoteInventories[peer] = inv;
        return inv;
    }

    // Enable inventory updates after profile acknowledgement.
    public bool MarkInventoryBootstrapReady(int peer) { inventoryBootstrapReady.Add(peer); return true; }
    public bool IsInventoryBootstrapReady(int peer) => inventoryBootstrapReady.Contains(peer);

    public bool TryGetGuestKey(int peer, out string key) => peerGuestKeys.TryGetValue(peer, out key!);
    public void SetGuestKey(int peer, string key) => peerGuestKeys[peer] = key;
    public bool TryGetGuestRecord(int peer, out GuestProfileRecord record) => peerGuestRecords.TryGetValue(peer, out record);
    public void SetGuestRecord(int peer, GuestProfileRecord record) => peerGuestRecords[peer] = record;
    public bool RemoveGuestData(int peer) => peerGuestKeys.Remove(peer) | peerGuestRecords.Remove(peer);

    public void OnPeerDisconnected(int peer)
    {
        temporaryInventories.Remove(peer);
        remotePositions.Remove(peer);
        remoteInventories.Remove(peer);
        RemotePlayers.Remove(peer);
        peerGuestKeys.Remove(peer);
        peerGuestRecords.Remove(peer);
        inventoryBootstrapReady.Remove(peer);
    }

    public void Reset()
    {
        temporaryInventories.Clear();
        remotePositions.Clear();
        remoteInventories.Clear();
        peerGuestKeys.Clear();
        peerGuestRecords.Clear();
        RemotePlayers.Clear();
        inventoryBootstrapReady.Clear();
    }
}
