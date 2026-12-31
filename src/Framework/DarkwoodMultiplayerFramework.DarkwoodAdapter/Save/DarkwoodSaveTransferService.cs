using System;
using System.Collections.Generic;
using System.IO;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Manage transfer progress and readiness for saves and snapshots.
/// </summary>
public sealed class DarkwoodSaveTransferService
{
    private readonly DarkwoodAdapterRuntime runtime;

    private readonly Dictionary<int, Guid> sentSaves = new Dictionary<int, Guid>();
    private readonly Dictionary<int, Guid> sentSnapshots = new Dictionary<int, Guid>();
    private readonly Dictionary<int, ReadyMessage> pendingSnapshotRequests = new Dictionary<int, ReadyMessage>();
    private ChunkTransferAssembler? incomingSave;
    private SaveTransferManifest incomingSaveManifest;
    private ChunkTransferAssembler? incomingSnapshot;
    private WorldSnapshotManifest incomingSnapshotManifest;
    private bool clientSnapshotReady;
    private bool clientRegistryRequestSent;
    private bool clientSnapshotManifestReceived;
    private bool clientRegistryStabilized;
    private float loadStartedAt;
    private int lastLoadBucket;
    private bool clientSaveLoadPending;
    private float nextRegistryRequestRetry;
    private WorldSnapshotApplied? lastSnapshotApplied;
    private float nextSnapshotAckRetry;
    private int snapshotAckRetryCount;
    private string transferProgressValue = string.Empty;

    public DarkwoodSaveTransferService(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

    public string TransferProgressValue => transferProgressValue;
    public void SetProgress(string value) => transferProgressValue = value;

    // Host send tracking.
    public void SetSentSave(int peer, Guid transferId) => sentSaves[peer] = transferId;
    public bool TryGetSentSave(int peer, out Guid transferId) => sentSaves.TryGetValue(peer, out transferId);
    public void SetSentSnapshot(int peer, Guid snapshotId) => sentSnapshots[peer] = snapshotId;
    public bool TryGetSentSnapshot(int peer, out Guid snapshotId) => sentSnapshots.TryGetValue(peer, out snapshotId);
    public void SetPendingSnapshotRequest(int peer, ReadyMessage ready) => pendingSnapshotRequests[peer] = ready;
    public bool TryGetPendingSnapshotRequest(int peer, out ReadyMessage ready) => pendingSnapshotRequests.TryGetValue(peer, out ready);
    public KeyValuePair<int, ReadyMessage>[] DrainPendingSnapshotRequests()
    {
        var array = new KeyValuePair<int, ReadyMessage>[pendingSnapshotRequests.Count];
        ((ICollection<KeyValuePair<int, ReadyMessage>>)pendingSnapshotRequests).CopyTo(array, 0);
        pendingSnapshotRequests.Clear();
        return array;
    }
    public int PendingSnapshotRequestCount => pendingSnapshotRequests.Count;

    // Guest save reception.
    public void BeginSaveReceive(SaveTransferManifest manifest)
    {
        incomingSaveManifest = manifest;
        incomingSave = new ChunkTransferAssembler(manifest.TransferId, manifest.TotalBytes, manifest.ChunkCount, manifest.Sha256);
        transferProgressValue = MultiplayerText.Format($"Receiving save: 0/{manifest.ChunkCount} (0%)");
    }

    /// <summary>Return true once all save chunks are ready to assemble.</summary>
    public bool AcceptSaveChunk(SaveTransferChunk chunk)
    {
        if (incomingSave == null) throw new InvalidDataException("Save data arrived before the manifest.");
        incomingSave.Add(chunk.TransferId, chunk.Index, chunk.Total, chunk.Data, chunk.Hash);
        transferProgressValue = MultiplayerText.Format($"Receiving save: {incomingSave.ReceivedChunks}/{incomingSave.ChunkCount} ({(int)(incomingSave.ReceivedChunks * 100f / incomingSave.ChunkCount)}%)");
        return incomingSave.IsComplete;
    }

    public byte[] FinishSaveReceive()
    {
        transferProgressValue = "Verifying and installing save";
        var data = incomingSave!.Build();
        incomingSave = null;
        return data;
    }

    public SaveTransferManifest PendingSaveManifest => incomingSaveManifest;

    // Guest snapshot reception.
    public void BeginSnapshotReceive(WorldSnapshotManifest manifest)
    {
        if (clientSnapshotManifestReceived) return;
        incomingSnapshotManifest = manifest;
        incomingSnapshot = new ChunkTransferAssembler(manifest.SnapshotId, manifest.TotalBytes, manifest.ChunkCount, manifest.Sha256, 64L * 1024 * 1024);
        clientRegistryRequestSent = true;
        clientSnapshotManifestReceived = true;
        transferProgressValue = MultiplayerText.Format($"Receiving world snapshot: 0/{manifest.ChunkCount} (0%)");
    }

    /// <summary>Return true once all snapshot chunks are ready to assemble.</summary>
    public bool AcceptSnapshotChunk(WorldSnapshotChunk chunk)
    {
        if (incomingSnapshot == null) throw new InvalidDataException("World snapshot chunk arrived before manifest.");
        incomingSnapshot.Add(chunk.SnapshotId, chunk.Index, chunk.Total, chunk.Data, chunk.Hash);
        transferProgressValue = MultiplayerText.Format($"Receiving world snapshot: {incomingSnapshot.ReceivedChunks}/{incomingSnapshot.ChunkCount} ({(int)(incomingSnapshot.ReceivedChunks * 100f / incomingSnapshot.ChunkCount)}%)");
        return incomingSnapshot.IsComplete;
    }

    public byte[] FinishSnapshotReceive()
    {
        var bytes = incomingSnapshot!.Build();
        incomingSnapshot = null;
        return bytes;
    }

    public WorldSnapshotManifest PendingSnapshotManifest => incomingSnapshotManifest;

    // Guest load and readiness state.
    public void MarkLoadStarted(float time) => loadStartedAt = time;
    public float LoadStartedAt => loadStartedAt;
    public void MarkLoadBucket(int bucket) => lastLoadBucket = bucket;
    public int LastLoadBucket => lastLoadBucket;
    public bool ClientSaveLoadPending { get => clientSaveLoadPending; set => clientSaveLoadPending = value; }

    public void MarkRegistryStabilized() => clientRegistryStabilized = true;
    public void MarkRegistryRequestSent() => clientRegistryRequestSent = true;
    public void ClearRegistryRequestSent() => clientRegistryRequestSent = false;
    public bool IsRegistryStabilized => clientRegistryStabilized;
    public bool IsRegistryRequestSent => clientRegistryRequestSent;
    public bool IsSnapshotManifestReceived => clientSnapshotManifestReceived;

    public void MarkSnapshotReady() => clientSnapshotReady = true;
    public bool IsSnapshotReady => clientSnapshotReady;

    public void RecordSnapshotAckSent(float realtimeNow) { snapshotAckRetryCount++; nextSnapshotAckRetry = realtimeNow + 2f; }
    public void RecordSnapshotApplied(WorldSnapshotApplied? applied)
    {
        lastSnapshotApplied = applied;
        snapshotAckRetryCount = 0;
        nextSnapshotAckRetry = 0f;
    }
    public WorldSnapshotApplied? LastSnapshotApplied => lastSnapshotApplied;
    public void ClearSnapshotApplied() { lastSnapshotApplied = null; snapshotAckRetryCount = 0; nextSnapshotAckRetry = 0f; }
    public bool ShouldRetrySnapshotAck(float realtimeNow)
    {
        if (clientSnapshotReady || lastSnapshotApplied == null || runtime.clientSession?.HandshakeComplete != true) return false;
        if (runtime.clientSession.Session.Lifecycle.State != ConnectionState.ApplyingSnapshot) return false;
        if (realtimeNow < nextSnapshotAckRetry) return false;
        nextSnapshotAckRetry = realtimeNow + 1f;
        return true;
    }
    public int SnapshotAckRetryCount => snapshotAckRetryCount;

    public void MarkRegistryRequestRetry(float time) => nextRegistryRequestRetry = time;
    public float NextRegistryRequestRetry => nextRegistryRequestRetry;

    // Cleanup.
    public void OnPeerDisconnected(int peer)
    {
        sentSaves.Remove(peer);
        sentSnapshots.Remove(peer);
        pendingSnapshotRequests.Remove(peer);
    }

    public void Reset()
    {
        sentSaves.Clear();
        sentSnapshots.Clear();
        pendingSnapshotRequests.Clear();
        incomingSave = null;
        incomingSnapshot = null;
        transferProgressValue = string.Empty;
        clientSnapshotReady = false;
        clientRegistryRequestSent = false;
        clientSnapshotManifestReceived = false;
        clientRegistryStabilized = false;
        loadStartedAt = 0f;
        lastLoadBucket = 0;
        clientSaveLoadPending = false;
        nextRegistryRequestRetry = 0f;
        lastSnapshotApplied = null;
        nextSnapshotAckRetry = 0f;
        snapshotAckRetryCount = 0;
    }
}
