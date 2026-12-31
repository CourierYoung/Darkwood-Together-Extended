using System;
using System.IO;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.Network;

public enum JoinPhase { Snapshotting, CatchingUp, CatchUpAcknowledged, Live }
public enum CatchUpResult { Ignore, SendBatch, ConfirmReady }

/// <summary>Keep a single batch in flight per peer. Retries must preserve its original contents.</summary>
public sealed class HostJoinCatchUp
{
    private readonly JoinCatchUpBuffer buffer;
    private readonly JoinCatchUpBuffer.Context context;
    private long expectedEventId;
    public JoinPhase Phase { get; private set; } = JoinPhase.Snapshotting;
    public Guid SnapshotId => context.SnapshotId;
    public int WorldEpoch => context.WorldEpoch;
    public long ServerTick => context.BaseServerTick;
    public int PeerId => context.PeerId;
    public double StartedAt => context.CreatedAt;
    public int EntityCount { get; private set; }
    public SnapshotCatchUpBatch Pending { get; private set; }

    public HostJoinCatchUp(JoinCatchUpBuffer buffer, JoinCatchUpBuffer.Context context)
    {
        this.buffer = buffer;
        this.context = context;
    }

    private void RequireActive()
    {
        if (context.Released || !buffer.TryGet(PeerId, out var active) || !ReferenceEquals(active, context))
            throw new InvalidDataException("join context released");
        if (context.NeedsResnapshot) throw new InvalidDataException(context.ResnapshotReason);
    }

    // Validate scene and registry first. A retry may resend only the current batch.
    public CatchUpResult SnapshotApplied(WorldSnapshotApplied applied)
    {
        if (applied.SnapshotId != SnapshotId || applied.ServerTick != ServerTick || applied.EntityCount < 0)
            throw new InvalidDataException("snapshot acknowledgement mismatch");
        if (Phase == JoinPhase.Live) return CatchUpResult.Ignore;
        RequireActive();
        if (Phase == JoinPhase.CatchingUp) return CatchUpResult.SendBatch;
        EntityCount = applied.EntityCount;
        return BuildNext();
    }

    private CatchUpResult BuildNext()
    {
        if (context.SentBatches >= CatchUpLimits.MaxBatchCount) throw new InvalidDataException("too many catch-up batches");
        var from = context.LastAckedRevision;
        if (!buffer.TryBuildBatchDetailed(PeerId, CatchUpLimits.MaxEntriesPerBatch, out var records, out var to,
                CatchUpLimits.MaxBatchBytes - CatchUpLimits.BatchHeaderBytes, CatchUpLimits.EntryHeaderBytes, CatchUpLimits.MaxPayloadBytes))
        {
            RequireActive(); // Never represent overflow or an oversized entry as an empty batch.
            to = from;
            context.LastSentRevision = to;
            context.SentBatches++;
        }
        var entries = new CatchUpEntryWire[records.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            var r = records[i];
            entries[i] = new CatchUpEntryWire((byte)r.Kind, r.Revision, r.EventId, r.Payload);
            if (r.EventId > 0) expectedEventId = r.EventId;
        }
        Pending = new SnapshotCatchUpBatch(SnapshotId, WorldEpoch, from, to, entries, context.SentBatches);
        SnapshotCatchUpCodec.ValidateBatch(Pending);
        Phase = JoinPhase.CatchingUp;
        return CatchUpResult.SendBatch;
    }

    public CatchUpResult CatchUpApplied(SnapshotCatchUpApplied applied)
    {
        if (applied.SnapshotId != SnapshotId || applied.WorldEpoch != WorldEpoch)
            throw new InvalidDataException("catch-up snapshot or epoch mismatch");
        if (Phase == JoinPhase.Live) return CatchUpResult.Ignore;
        RequireActive();
        if (Phase != JoinPhase.CatchingUp) throw new InvalidDataException("no catch-up batch in flight");
        if (applied.BatchCount < Pending.BatchId) return CatchUpResult.Ignore;
        if (applied.BatchCount != Pending.BatchId || applied.AppliedWorldRevision != Pending.ToWorldRevision
            || applied.LastWorldEventId != expectedEventId || !buffer.Ack(PeerId, applied.AppliedWorldRevision))
            throw new InvalidDataException("catch-up acknowledgement mismatch");
        Phase = JoinPhase.CatchUpAcknowledged;
        if (buffer.HasPendingAbove(PeerId, applied.AppliedWorldRevision)) return BuildNext();
        buffer.Release(PeerId);
        Pending = default;
        Phase = JoinPhase.Live;
        return CatchUpResult.ConfirmReady;
    }
}

/// <summary>Create after binding and snapshot validation. Apply entries on the Unity main thread.</summary>
public sealed class ClientJoinCatchUp
{
    public Guid SnapshotId { get; }
    public int WorldEpoch { get; }
    public long AppliedRevision { get; private set; }
    public int BatchCount { get; private set; }
    public long LastEventId { get; private set; }
    public bool Failed { get; private set; }

    public ClientJoinCatchUp(Guid snapshotId, int worldEpoch, long snapshotRevision)
    {
        if (snapshotId == Guid.Empty || worldEpoch <= 0 || snapshotRevision <= 0)
            throw new InvalidDataException("invalid snapshot baseline");
        SnapshotId = snapshotId;
        WorldEpoch = worldEpoch;
        AppliedRevision = snapshotRevision;
    }

    public SnapshotCatchUpApplied Apply(SnapshotCatchUpBatch batch, Action<CatchUpEntryWire> apply)
    {
        if (Failed) throw new InvalidDataException("failed catch-up requires new snapshot");
        try
        {
            SnapshotCatchUpCodec.ValidateBatch(batch);
            if (batch.SnapshotId != SnapshotId || batch.WorldEpoch != WorldEpoch)
                throw new InvalidDataException("catch-up snapshot or epoch mismatch");
            if (batch.BatchId <= BatchCount)
            {
                if (batch.ToWorldRevision > AppliedRevision || (batch.BatchId == BatchCount && batch.ToWorldRevision != AppliedRevision))
                    throw new InvalidDataException("conflicting duplicate batch");
                return Ack();
            }
            // Shared revisions and coalescing can leave gaps. Only batch boundaries must be contiguous.
            if (batch.BatchId != BatchCount + 1 || batch.BaseWorldRevision != AppliedRevision)
                throw new InvalidDataException("catch-up batch gap");
            var eventId = LastEventId;
            foreach (var entry in batch.Entries)
            {
                if (entry.EventId > 0)
                {
                    if (entry.EventId <= eventId) throw new InvalidDataException("duplicate or stale world event");
                    eventId = entry.EventId;
                }
            }
            foreach (var entry in batch.Entries) apply(entry);
            LastEventId = eventId;
            BatchCount = batch.BatchId;
            AppliedRevision = batch.ToWorldRevision;
            return Ack();
        }
        catch
        {
            Failed = true;
            throw;
        }
    }

    private SnapshotCatchUpApplied Ack() => new SnapshotCatchUpApplied(SnapshotId, WorldEpoch, AppliedRevision, LastEventId, BatchCount);
}
