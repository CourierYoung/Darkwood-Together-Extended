using System;
using DarkwoodMultiplayerFramework.Core;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    public event Action<string>? SceneChanged;
    public event Action<ConnectionState>? StateChanged;
    private void SetState(ConnectionState next)
    {
        if (State == next) return;
        State = next;
        Session.State = next; // Keep the session context in sync.
        log?.LogInfo($"Connection state: {StateText(next)}.");
        StateChanged?.Invoke(next);
    }
    private ConnectionState DetectState()
    {
        if (hostSession == null && clientSession == null)
            return SessionError.Length == 0 ? ConnectionState.Disconnected : ConnectionState.Failed;
        if (hostSession != null) return hostSession.IsActive ? ConnectionState.Ready : ConnectionState.Connecting;
        if (clientSession == null) return ConnectionState.Disconnected;
        if (sessionError.Length>0||clientSession.Session.Lifecycle.State == ConnectionState.Failed) return ConnectionState.Failed;
        if (!clientSession.HandshakeComplete) return clientSession.Session.Lifecycle.State;
        if (Player.Instance == null) return ConnectionState.LoadingSave;
        if (clientSession != null && !SaveState.IsSnapshotReady) return clientSession.Session.Lifecycle.State;
        if (registryDirty) return ConnectionState.BuildingRegistry;
        return ConnectionState.Ready;
    }
    private static string StateText(ConnectionState state) => state switch
    {
        ConnectionState.Disconnected => "Disconnected",
        ConnectionState.Connecting => "Connecting",
        ConnectionState.VersionChecking => "Checking versions",
        ConnectionState.SaveTransfer => "Preparing save",
        ConnectionState.LoadingSave => "Loading save",
        ConnectionState.BuildingRegistry => "Matching objects",
        ConnectionState.ApplyingSnapshot => "Syncing world",
        ConnectionState.Ready => "Ready",
        ConnectionState.Failed => "Failed",
        ConnectionState.Stopping => "Stopping",
        _ => state.ToString()
    };
    private bool IsNetworkConnected() => hostSession?.IsActive == true || clientSession?.HandshakeComplete == true;
    private ushort Port => (ushort)Mathf.Clamp(portConfig?.Value ?? 17777, 1, 65535);
}
