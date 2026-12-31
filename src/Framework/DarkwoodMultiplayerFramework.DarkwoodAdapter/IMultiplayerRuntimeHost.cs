using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Keep the services' runtime dependencies explicit.
/// </summary>
internal interface IMultiplayerRuntimeHost
{
    SessionContext Session { get; }
    IReadOnlyCollection<int> ReadyPeers { get; }
    long ServerTick { get; }
    string CurrentScene { get; }
    /// <summary>Entity registry for melee hits and enemy damage.</summary>
    DarkwoodEntityReplication Replication { get; }
    /// <summary>Remote player positions for rescue and downed state.</summary>
    DarkwoodPlayerService Players { get; }
    /// <summary>Authoritative held item for each player.</summary>
    /// <param name="held">Pass null to clear the held item.</param>
    void SetHeldItem(int peer, HeldItemStatePayload? held);
    bool TryGetHeldItem(int peer, out HeldItemStatePayload held);
    /// <summary>Local peer ID assigned during the handshake, or zero for the host.</summary>
    int LocalPeerId { get; }

    void BroadcastInventory(InventoryStateMessage inventory);
    void Queue(int peer, ProtocolMessageType type, byte[] payload);
    /// <summary>Send to the host only when running as a client.</summary>
    void SendToHost(ProtocolMessageType type, byte[] payload);
    /// <summary>Defer shutdown until the all-downed ending callback.</summary>
    void ScheduleStop(float delay);

    void LogInfo(string message);
    void LogWarning(string message);
}
