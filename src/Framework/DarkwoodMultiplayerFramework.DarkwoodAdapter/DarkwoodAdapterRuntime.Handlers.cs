using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Entities;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    // Register message handlers.
    private readonly NetworkMessageRouter router = new NetworkMessageRouter();

    private HostCommitHandlers? commitHandlers;
    private void RegisterMessageHandlers()
    {
        router.Register(new HostSaveHandlers(this));
        router.Register(new HostSnapshotHandlers(this));
        router.Register(new HostPlayerHandlers(this));
        router.Register(new HostActionHandlers(this));
        router.Register(new HostInventoryHandlers(this));
        router.Register(commitHandlers = new HostCommitHandlers(this));
        router.Register(new ClientCommitHandlers(this));
#if !TOGETHER
        router.Register(new ClientTestHandlers(this));
#endif
        router.Register(new HostRescueHandlers(this));
        router.Register(new ClientSaveHandlers(this));
        router.Register(new ClientSnapshotHandlers(this));
        router.Register(new ClientEntityHandlers(this));
        router.Register(new ClientPlayerHandlers(this));
        router.Register(new ClientLifecycleHandlers(this));
    }

    private bool DispatchToRouter(PeerContext peer, ProtocolEnvelope envelope)
        => router.Dispatch(peer, envelope);

    // Host handlers.
    private sealed class HostSaveHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public HostSaveHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            type == ProtocolMessageType.SaveTransferRequest || type == ProtocolMessageType.SaveTransferApplied;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            if (envelope.MessageType == ProtocolMessageType.SaveTransferRequest)
            {
                ReplicationProtocolCodec.DecodeSaveTransferRequest(envelope.Payload);
                runtime.PrepareSave(peer.PeerId);
            }
            else
            {
                var applied = ReplicationProtocolCodec.DecodeSaveTransferApplied(envelope.Payload);
                if (!runtime.SaveState.TryGetSentSave(peer.PeerId, out var expected) || expected != applied.TransferId)
                    throw new InvalidDataException("Save acknowledgement does not match active transfer.");
                if (!runtime.saveWindows.TryGetValue(peer.PeerId, out var window)) throw new InvalidDataException("Unknown save window");
                window.Events.Acknowledge(applied.TransferId);
                runtime.log?.LogInfo($"Peer {peer.PeerId} installed verified save {applied.TransferId}.");
            }
        }
    }

    private sealed class HostSnapshotHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public HostSnapshotHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            runtime.IsHost && (type == ProtocolMessageType.WorldSnapshotApplied ||
            type == ProtocolMessageType.SnapshotCatchUpApplied || type == ProtocolMessageType.SnapshotResyncRequest ||
            type == ProtocolMessageType.Ready);

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            if (envelope.MessageType == ProtocolMessageType.Ready)
            {
                runtime.PrepareSnapshot(peer.PeerId, ReplicationProtocolCodec.DecodeReady(envelope.Payload));
                return;
            }
            if (!runtime.joinStates.TryGetValue(peer.PeerId, out var state) ||
                !runtime.SaveState.TryGetSentSnapshot(peer.PeerId, out var expected) || expected != state.SnapshotId)
                throw new InvalidDataException("snapshot acknowledgement without active join");
            if (state.Phase == JoinPhase.Live) return;
            try
            {
                if (state.WorldEpoch != runtime.worldEpoch || runtime.registryDirty)
                    throw new InvalidDataException("world changed during join");
                CatchUpResult result;
                if (envelope.MessageType == ProtocolMessageType.SnapshotResyncRequest)
                {
                    var request = SnapshotCatchUpCodec.DecodeResync(envelope.Payload);
                    if (request.SnapshotId == expected && request.WorldEpoch == state.WorldEpoch)
                        runtime.AbortJoin(peer.PeerId, request.Reason);
                    return;
                }
                if (envelope.MessageType == ProtocolMessageType.SnapshotCatchUpApplied)
                {
                    var applied = SnapshotCatchUpCodec.DecodeApplied(envelope.Payload);
                    result = state.CatchUpApplied(applied);
                    runtime.log?.LogInfo($"[CATCHUP] peer={peer.PeerId} ackBatch={applied.BatchCount} ackRev={applied.AppliedWorldRevision} result={result}");
                }
                else
                {
                    var applied = ReplicationProtocolCodec.DecodeWorldSnapshotApplied(envelope.Payload);
                    if (applied.Scene != runtime.CurrentScene || applied.RegistryDigest != runtime.RegistryDigest)
                        throw new InvalidDataException("snapshot scene or registry mismatch");
                    result = state.SnapshotApplied(applied);
                }
                if (result == CatchUpResult.SendBatch) runtime.QueueCatchUp(state);
                else if (result == CatchUpResult.ConfirmReady)
                {
                    ConfirmReady(peer, state.SnapshotId, state.EntityCount);
                    runtime.log?.LogInfo($"[CATCHUP] peer={peer.PeerId} snapshot={state.SnapshotId} currentRev={runtime.CurrentWorldRevision} phase=Live joinDuration={(Time.unscaledTime - state.StartedAt):F1}s");
                }
            }
            catch (Exception error)
            {
                runtime.AbortJoin(peer.PeerId, error.Message);
            }
        }

        private void ConfirmReady(PeerContext peer, Guid snapshotId, int entityCount)
        {
            if (runtime.readyPeers.Contains(peer.PeerId)) return;
            var hostPosition = Player.Instance != null ? Player.Instance.transform.position : Vector3.zero;
            var day = global::Core.currentProfile?.day ?? 0;
            var record = runtime.Players.ResolveGuestProfile(peer.PeerId, runtime.Players.TryGetGuestKey(peer.PeerId, out var guestKey) ? guestKey : null, day, hostPosition, out var spawn);
            runtime.Players.TryGetInventory(peer.PeerId, out var shadow);
            var hostMaxHealth = Player.Instance != null ? Player.Instance.maxHealth : 100f;
            runtime.Combat.RegisterPeer(peer.PeerId, hostMaxHealth);
            var guestPayload = ReplicationProtocolCodec.Encode(new GuestProfileMessage(shadow.CaptureState(peer.PeerId), spawn.x, spawn.y, spawn.z, record.Day, record.JoinCount, hostMaxHealth, hostMaxHealth, false));
#if TOGETHER
            guestPayload = DarkwoodTogether.Fix.GuestCharacter(peer.PeerId, guestPayload);
#endif
            runtime.Queue(peer.PeerId, ProtocolMessageType.GuestProfile, guestPayload);
            runtime.Players.PersistGuestProfile(peer.PeerId);
            runtime.readyPeers.Add(peer.PeerId);
            runtime.Queue(peer.PeerId, ProtocolMessageType.Ready, ReplicationProtocolCodec.Encode(new ReadyMessage(runtime.CurrentScene, runtime.RegistryDigest)));
            runtime.SendInitialFlow(peer.PeerId);
            runtime.SendHostPose(peer.PeerId);
            runtime.log?.LogInfo($"Peer {peer.PeerId} READY after catch-up {snapshotId}, {entityCount} entities.");
        }
    }

    private sealed class HostPlayerHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public HostPlayerHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) => type == ProtocolMessageType.PlayerPose && runtime.IsHost;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            var pose = ReplicationProtocolCodec.DecodePlayerPose(envelope.Payload);
            if (!runtime.readyPeers.Contains(peer.PeerId) || pose.Scene != runtime.CurrentScene) return;
            var flags = runtime.Combat.AcceptPeerPose(peer.PeerId, pose.MaxHealth, pose.Flags);
            // Apply only on the host. Observers get the resulting authoritative Item delta.
            runtime.ApplyGuestDrag(peer.PeerId, pose, flags);
            pose = new PlayerPoseMessage(peer.PeerId, pose.Sequence, runtime.CurrentScene, pose.X, pose.Y, pose.Z, pose.Qx, pose.Qy, pose.Qz, pose.Qw, pose.MaxHealth, flags, pose.TorsoClip, pose.TorsoFrame, pose.LegsClip, pose.LegsFrame);
            runtime.Players.UpdateRemotePosition(peer.PeerId, new Vector3(pose.X, pose.Y, pose.Z));
            runtime.Players.RemotePlayers.Apply(pose, 0);
            var payload = ReplicationProtocolCodec.Encode(pose);
            foreach (var readyPeer in runtime.ReadyPeersSnapshot) if (readyPeer != peer.PeerId) runtime.Queue(readyPeer, ProtocolMessageType.PlayerPose, payload);
        }
    }

    private sealed class HostActionHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public HostActionHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) => type == ProtocolMessageType.ActionRequest;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
            => runtime.HandleActionRequest(peer.PeerId, ReplicationProtocolCodec.DecodeActionRequest(envelope.Payload));
    }

    private sealed class HostInventoryHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public HostInventoryHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) => runtime.IsHost && (type == ProtocolMessageType.InventoryState || type == ProtocolMessageType.PlayerInventoryState || type == ProtocolMessageType.GuestProfileApplied || type == ProtocolMessageType.ContainerStateReport);

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            if (envelope.MessageType == ProtocolMessageType.GuestProfileApplied)
            {
                // Allow uploads once the guest confirms the initial inventory.
                runtime.Players.MarkInventoryBootstrapReady(peer.PeerId);
#if !TOGETHER
                if (runtime.AutoSelfTest) runtime.RunInventoryBootstrapSelfCheck(peer.PeerId);
#endif
                runtime.log?.LogInfo($"[INV-BOOTSTRAP] peer={peer.PeerId} acknowledged guest profile. Inventory updates enabled.");
                return;
            }
            if (envelope.MessageType == ProtocolMessageType.PlayerInventoryState)
            {
                // Reconcile the host's inventory mirror against the live guest inventory.
                var state = ReplicationProtocolCodec.DecodePlayerInventoryState(envelope.Payload);
                // Reject uploads until the client has applied and acknowledged the host profile.
                if (!runtime.Players.IsInventoryBootstrapReady(peer.PeerId))
                {
                    runtime.Players.RebuildInventoryTopologyOnly(peer.PeerId, state);
                    runtime.log?.LogInfo($"[INV-BOOTSTRAP] Ignoring inventory contents before host profile acknowledgement for peer {peer.PeerId}. Capacity only backpack={state.Backpack.Length} hotbar={state.Hotbar.Length}.");
                    return;
                }
                if (runtime.Players.RebuildInventory(peer.PeerId, state))
                    runtime.log?.LogInfo($"[INV-BOOTSTRAP] Host rebuilt inventory mirror for player {peer.PeerId}.");
                return;
            }
            var inventory = ReplicationProtocolCodec.DecodeInventoryState(envelope.Payload);
            var id = new EntityId(inventory.Value, inventory.Persistent);
            if (!runtime.replication.TryGetInventory(id, out var target) || target == null ||
                !DarkwoodEntityStateAdapter.IsShared(target) || inventory.Revision > uint.MaxValue) return;
            if (runtime.replication.TryGetInventoryState(id, out var current) && !ContainerRevisionGate.TryAdvance(inventory.Revision, current.Revision, out _))
            {
                runtime.log?.LogWarning($"Container conflict id={inventory.Value:X16} player={peer.PeerId} base={inventory.Revision} current={current.Revision}. Returning current contents.");
                runtime.Queue(peer.PeerId, ProtocolMessageType.InventoryState, ReplicationProtocolCodec.Encode(current));
            }
            else if (!runtime.replication.Apply(inventory))
            {
                runtime.missingEntities.Add(new EntityId(inventory.Value, inventory.Persistent));
                runtime.log?.LogWarning($"Waiting for missing runtime container id={inventory.Value:X16} name={inventory.Name} to spawn.");
            }
            else
            {
                runtime.JoinRecordInventory(inventory, envelope.Payload);
                foreach (var readyPeer in runtime.ReadyPeersSnapshot) if (readyPeer != peer.PeerId) runtime.Queue(readyPeer, ProtocolMessageType.InventoryState, envelope.Payload);
                runtime.log?.LogInfo($"Host applied and relayed container id={inventory.Value:X16} player={peer.PeerId} revision={inventory.Revision} slots={inventory.Slots.Length}.");
            }
        }
    }

    private sealed class HostCommitHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public HostCommitHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            runtime.IsHost && (type == ProtocolMessageType.InventoryCommit || type == ProtocolMessageType.InventoryTransactionCommit || type == ProtocolMessageType.ContainerCommit || type == ProtocolMessageType.PickupCommit || type == ProtocolMessageType.DropCommit || type == ProtocolMessageType.RemoveWorldItem || type == ProtocolMessageType.TrapTriggered);

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            try
            {
                if (envelope.MessageType == ProtocolMessageType.InventoryCommit) HandleInventoryCommit(peer, ReplicationProtocolCodec.DecodeInventoryCommit(envelope.Payload));
                else if (envelope.MessageType == ProtocolMessageType.InventoryTransactionCommit) HandleInventoryTransactionCommit(peer, ReplicationProtocolCodec.DecodeInventoryTransactionCommit(envelope.Payload));
                else if (envelope.MessageType == ProtocolMessageType.ContainerCommit) HandleContainerCommitLegacy(peer, ReplicationProtocolCodec.DecodeContainerCommit(envelope.Payload));
                else if (envelope.MessageType == ProtocolMessageType.PickupCommit) HandlePickupCommit(peer, ReplicationProtocolCodec.DecodePickupCommit(envelope.Payload));
                else if (envelope.MessageType == ProtocolMessageType.DropCommit) HandleDropCommit(peer, ReplicationProtocolCodec.DecodeDropCommit(envelope.Payload));
                else if (envelope.MessageType == ProtocolMessageType.RemoveWorldItem)
                {
                    var m = ReplicationProtocolCodec.DecodeRemoveWorldItem(envelope.Payload);
                    runtime.HandleRemoveWorldItemRequest(peer.PeerId, new Core.EntityId(m.EntityValue, m.Persistent));
                }
                else if (envelope.MessageType == ProtocolMessageType.TrapTriggered)
                {
                    var m = ReplicationProtocolCodec.DecodeTrapTriggered(envelope.Payload);
                    runtime.HandleTrapTriggeredRequest(peer.PeerId, new Core.EntityId(m.EntityValue, m.Persistent));
                }
            }
            catch (Exception error) { runtime.log?.LogWarning($"[COMMIT] handle failed peer={peer.PeerId} type={envelope.MessageType}: {error.Message}"); }
        }

        private int CanonicalPlayer(int peerId, int claimedPlayerId)
        {
            if (claimedPlayerId != peerId) { /* warning logged in caller */ }
            return peerId;
        }

        private readonly Dictionary<int, int> lastAcceptedPlayerInventoryRevision = new Dictionary<int, int>();
        private int GetLastAcceptedPlayerRev(int pid) { int v; return lastAcceptedPlayerInventoryRevision.TryGetValue(pid, out v) ? v : 0; }

        // Require increasing revisions before rebuilding and relaying the player's inventory.
        private void HandleInventoryCommit(PeerContext peer, InventoryCommitMessage msg)
        {
            var pid = CanonicalPlayer(peer.PeerId, msg.PlayerId);
            if (pid != msg.PlayerId) runtime.log?.LogWarning($"[INV-COMMIT] Peer mismatch: connection={peer.PeerId} reported={msg.PlayerId}. Using {pid}.");
            int last; lastAcceptedPlayerInventoryRevision.TryGetValue(pid, out last);
            if (msg.Revision <= last) { runtime.log?.LogInfo($"[INV-COMMIT] Discarded stale inventory player={pid} staleRev={msg.Revision} lastAccepted={last}"); return; }
            lastAcceptedPlayerInventoryRevision[pid] = msg.Revision;
            runtime.Players.RebuildInventoryFromSnapshot(pid, msg.Backpack, msg.Hotbar, msg.Revision);
            var payloadBytes = ReplicationProtocolCodec.Encode(new PlayerInventoryStatePayload(msg.Backpack, msg.Hotbar, msg.Revision, pid));
            foreach (var rp in runtime.ReadyPeersSnapshot) if (rp != peer.PeerId) runtime.Queue(rp, ProtocolMessageType.PlayerInventoryState, payloadBytes);
            runtime.log?.LogInfo($"[INV-COMMIT] peer={peer.PeerId} player={pid} rev={msg.Revision} accepted. Rebuilt and relayed inventory.");
        }

        // Validate every container revision before applying any part of the transaction.
        private void HandleInventoryTransactionCommit(PeerContext peer, InventoryTransactionCommitMessage msg)
        {
            var pid = peer.PeerId;
            var key = (pid, msg.TransactionId);
            if (accepted.TryGetValue(key, out var previous))
            {
                foreach (var reply in previous) runtime.Queue(pid, ProtocolMessageType.ContainerCommitAck, reply);
                return;
            }
            if (!runtime.Players.TryGetInventory(pid, out var shadow)) throw new InvalidOperationException("Missing player shadow");
            var playerBefore = shadow.CaptureState(pid);
            var mutations = msg.ContainerMutations;
            runtime.SyncHealth.IncContainerTxRecv(mutations.Length);
            var bases = new List<(EntityId id, uint expected, uint current)>();
            var before = new List<InventoryStateMessage>();
            var after = new List<InventoryStateMessage>();
            var valid = msg.CanCommit(GetLastAcceptedPlayerRev(pid));
            foreach (var cm in mutations)
            {
                var id = new EntityId(cm.ContainerValue, cm.ContainerPersistent);
                if (!runtime.replication.TryGetInventory(id, out var inv) || inv == null || inv.slots == null ||
                    !DarkwoodEntityStateAdapter.IsShared(inv))
                {
                    valid = false;
                    continue;
                }
                var current = runtime.replication.EnsureContainerRevision(id);
                bases.Add((id, cm.BaseRevision, current));
                before.Add(DarkwoodEntityStateAdapter.CaptureInventory(id, inv, current));
            }
            var committed = false;
            try
            {
                committed = valid && ContainerCommitBatch.TryApply(bases, index =>
                {
                    var entry = bases[index];
                    if (!runtime.replication.TryGetInventory(entry.id, out var inv) || inv == null)
                        throw new InvalidOperationException("Container disappeared");
                    var contents = mutations[index].Slots;
                    DarkwoodInventoryAdapter.Apply(inv, DarkwoodEntityStateAdapter.ToDarkwoodSlots(contents));
                    var result = runtime.replication.CaptureAuthoritativeInventoryWithRevision(entry.id, entry.current + 1);
                    if (result.Slots.Length < contents.Length ||
                        !DarkwoodEntityStateAdapter.SlotsEqual(result.Slots.Take(contents.Length).ToArray(), contents) ||
                        result.Slots.Skip(contents.Length).Any(slot => !string.IsNullOrEmpty(slot.Type)))
                        throw new InvalidDataException("Container readback differs");
                    after.Add(result);
                }, index =>
                {
                    var entry = bases[index];
                    if (!runtime.replication.TryGetInventory(entry.id, out var inv) || inv == null)
                        throw new InvalidOperationException("Container missing during rollback");
                    DarkwoodInventoryAdapter.Apply(inv, DarkwoodEntityStateAdapter.ToDarkwoodSlots(before[index].Slots));
                    runtime.replication.CaptureAuthoritativeInventoryWithRevision(entry.id, entry.current);
                }, () =>
                {
                    runtime.Players.RebuildInventoryFromSnapshot(pid, msg.Backpack, msg.Hotbar, msg.PlayerInventoryRevision);
                    lastAcceptedPlayerInventoryRevision[pid] = msg.PlayerInventoryRevision;
                });
            }
            catch (AggregateException error)
            {
                runtime.Players.RebuildInventoryFromSnapshot(pid, playerBefore.Backpack, playerBefore.Hotbar, playerBefore.Revision);
                runtime.log?.LogWarning($"[TX-ROLLBACK] peer={pid} failures={error.InnerExceptions.Count}: {error.Message}");
                if (error.InnerExceptions.Count > 1)
                {
                    runtime.Queue(pid, ProtocolMessageType.Error, ReplicationProtocolCodec.Encode(new ProtocolErrorMessage("RESYNC_REQUIRED","Container rollback incomplete")));
                    return;
                }
            }
            if (!committed)
            {
                var corrections = before.Select(s => new ContainerReconcileMessage(msg.TransactionId, s.Value, s.Persistent,
                    (uint)s.Revision, s.Slots)).ToArray();
                var reconcile = new TransactionReconcileMessage(msg.TransactionId, pid,
                    Math.Max(playerBefore.Revision, GetLastAcceptedPlayerRev(pid)), playerBefore.Backpack, playerBefore.Hotbar, corrections);
                runtime.SyncHealth.IncContainerTxConflict(mutations.Length);
                runtime.Queue(pid, ProtocolMessageType.TransactionReconcile, ReplicationProtocolCodec.Encode(reconcile));
                runtime.log?.LogWarning($"[TX-RECONCILE] peer={pid} tid={msg.TransactionId} containers={corrections.Length}");
                return;
            }
            // Persist the accepted owner before replying, including quick transfers
            // followed immediately by disconnect. Temporary dream inventories opt out.
            runtime.Players.PersistGuestProfile(pid);
            var replies = after.Select(s => ReplicationProtocolCodec.Encode(new ContainerCommitAckMessage(
                msg.TransactionId, s.Value, s.Persistent, (uint)s.Revision))).ToArray();
            if (accepted.Count >= 512) accepted.Remove(accepted.Keys.First());
            accepted.Add(key, replies);
            foreach (var state in after) runtime.BroadcastInventory(state, pid);
            foreach (var reply in replies) runtime.Queue(pid, ProtocolMessageType.ContainerCommitAck, reply);
            runtime.SyncHealth.IncContainerTxAccepted(after.Count);
            runtime.log?.LogInfo($"[TX-ACCEPT] peer={pid} tid={msg.TransactionId} containers={after.Count}");
        }

        private readonly Dictionary<(int peer, Guid transaction), byte[][]> accepted = new();
        internal void ReleasePeer(int? peer)
        {
            if (!peer.HasValue)
            {
                lastAcceptedPlayerInventoryRevision.Clear();
                localDropTokenSeen.Clear();
                accepted.Clear();
                return;
            }
            lastAcceptedPlayerInventoryRevision.Remove(peer.Value);
            foreach (var key in accepted.Keys.Where(k => k.peer == peer.Value).ToArray()) accepted.Remove(key);
            foreach (var key in localDropTokenSeen.Keys.Where(k => k.PeerId == peer.Value).ToArray()) localDropTokenSeen.Remove(key);
        }

        private void HandleContainerCommitLegacy(PeerContext peer, ContainerCommitMessage msg)
        {
            var pid = CanonicalPlayer(peer.PeerId, msg.PlayerId);
            runtime.log?.LogWarning($"[LEGACY-CONTAINER-COMMIT] peer={peer.PeerId} sent legacy ContainerCommit. Use InventoryTransactionCommit.");
            var cid = new EntityId(msg.ContainerValue, msg.ContainerPersistent);
            if (!runtime.replication.TryGetInventory(cid, out var container) || container == null || !DarkwoodEntityStateAdapter.IsShared(container)) return;
            uint hostRev = runtime.replication.GetContainerRevision(cid);
            if (hostRev == 0) hostRev = runtime.replication.EnsureContainerRevision(cid);
            if ((uint)msg.BaseContainerRevision != hostRev)
            {
                runtime.log?.LogWarning($"[LEGACY-CONFLICT] peer={peer.PeerId} container=0x{msg.ContainerValue:X8} baseRev={msg.BaseContainerRevision} hostRev={hostRev}");
                if (runtime.replication.TryCaptureAuthoritativeInventory(cid, out var canonical))
                {
                    var recon = new ContainerReconcileMessage(msg.TransactionId, msg.ContainerValue, msg.ContainerPersistent, (uint)canonical.Revision, canonical.Slots);
                    runtime.Queue(peer.PeerId, ProtocolMessageType.ContainerReconcile, ReplicationProtocolCodec.Encode(recon));
                }
                return;
            }
            var slots = new DarkwoodInventorySlot[msg.ContainerSlots.Length];
            for (var i = 0; i < slots.Length; i++) { var s = msg.ContainerSlots[i]; slots[i] = new DarkwoodInventorySlot { Type = s.Type, Amount = s.Amount, Durability = s.Durability, Quality = s.Quality, Recipe = s.Recipe, Equipment = s.Equipment }; }
            DarkwoodInventoryAdapter.Apply(container, slots);
            try { container.refreshItems(); } catch (Exception) { }
            uint newRev = runtime.replication.IncrementContainerRevision(cid);
            var broadcast = runtime.replication.CaptureAuthoritativeInventoryWithRevision(cid, newRev);
            runtime.BroadcastInventory(broadcast, pid);
            runtime.Queue(peer.PeerId, ProtocolMessageType.ContainerCommitAck, ReplicationProtocolCodec.Encode(new ContainerCommitAckMessage(msg.TransactionId, msg.ContainerValue, msg.ContainerPersistent, newRev)));
            if (msg.BackpackAfter != null && msg.BackpackAfter.Length > 0)
            {
                if (msg.PlayerInventoryRevision > GetLastAcceptedPlayerRev(pid))
                {
                    lastAcceptedPlayerInventoryRevision[pid] = msg.PlayerInventoryRevision;
                    runtime.Players.RebuildInventoryFromSnapshot(pid, msg.BackpackAfter, msg.HotbarAfter, msg.PlayerInventoryRevision);
                }
            }
        }

        private void HandlePickupCommit(PeerContext peer, PickupCommitMessage msg)
        {
            var pid = CanonicalPlayer(peer.PeerId, msg.PlayerId);
            var rid = new EntityId(msg.RuntimeEntityId, msg.Persistent);
            var ent = runtime.RuntimeEntities;
            bool entityExisted = false;
            if (ent != null && ent.TryGetRuntimeEntity(rid, out var source) && source != null
                && runtime.replication.TryGetInventory(rid, out var inventory) && inventory != null
                && inventory.invType == Inventory.InvType.itemInv && inventory.slots.Count > 0)
            {
                var item = inventory.slots[0].invItem;
                entityExisted = !InvItemClass.isNull(item) && item.type == msg.ItemType && item.amount == msg.Amount &&
                    msg.PlayerInventoryRevision > GetLastAcceptedPlayerRev(pid) &&
                    (msg.Persistent || (ent.Registry.TryGet(msg.RuntimeEntityId, out var record) && record.Kind == RuntimeEntityKind.DroppedItem));
            }
            runtime.SyncHealth.IncPickupCommitRecv();
            runtime.log?.LogInfo($"[PICKUP-COMMIT-RECV] peer={peer.PeerId} runtime=0x{rid.Value:X8} type={msg.ItemType} x{msg.Amount} rev={msg.PlayerInventoryRevision}");
            if (entityExisted)
            {
                // Remove the collected item on the host as well as broadcasting its despawn.
                var hostRoot = runtime.replication.TryGetBinding(rid, out var b) ? b.Root : null;
                if (msg.Persistent)
                {
                    var removed = runtime.replication.ForceDespawn(rid);
                    var payload = ReplicationProtocolCodec.Encode(new EntityDeltaMessage(runtime.CurrentScene, ++runtime.serverTick,
                        Array.Empty<EntityStateWire>(), new[] { removed }));
                    runtime.JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.EntityDelta, payload);
                    foreach (var rp in runtime.ReadyPeersSnapshot) runtime.Queue(rp, ProtocolMessageType.EntityDelta, payload);
                }
                else
                {
                    ent!.BroadcastDespawn(msg.RuntimeEntityId, RuntimeEntityDespawnReason.Collected);
                    runtime.replication.UnregisterRuntimeEntity(rid);
                }
                if (hostRoot != null)
                {
                    try { UnityEngine.Object.Destroy(hostRoot); }
                    catch (Exception error) { runtime.log?.LogWarning($"[PICKUP-DESPAWN] Host cleanup failed after despawn: {error.Message}"); }
                }
                if (msg.PlayerInventoryRevision > GetLastAcceptedPlayerRev(pid))
                {
                    lastAcceptedPlayerInventoryRevision[pid] = msg.PlayerInventoryRevision;
                    runtime.Players.RebuildInventoryFromSnapshot(pid, msg.BackpackAfter, msg.HotbarAfter, msg.PlayerInventoryRevision);
                }
                runtime.log?.LogInfo($"[PICKUP-DESPAWN] peer={peer.PeerId} runtime=0x{rid.Value:X8} despawned, host object {(hostRoot != null ? "removed" : "absent or persistent")}. Rebuilt inventory mirror.");
            }
            else
            {
                runtime.log?.LogWarning($"[PICKUP-RECONCILE] peer={peer.PeerId} runtime=0x{rid.Value:X8} already removed. Sending current inventory.");
                if (runtime.Players.TryGetInventory(pid, out var shadow))
                {
                    var snap = shadow.CaptureState(pid);
                    runtime.Queue(peer.PeerId, ProtocolMessageType.PickupReconcile, ReplicationProtocolCodec.Encode(snap));
                }
            }
        }

        private struct DropTokenKey : System.IEquatable<DropTokenKey> { public int PeerId; public ulong Token; public DropTokenKey(int p, ulong t){PeerId=p;Token=t;} public bool Equals(DropTokenKey o)=>PeerId==o.PeerId&&Token==o.Token; public override bool Equals(object o)=>o is DropTokenKey k&&Equals(k); public override int GetHashCode()=>PeerId.GetHashCode()^Token.GetHashCode(); }
        private readonly Dictionary<DropTokenKey, byte[]> localDropTokenSeen = new();
        private void HandleDropCommit(PeerContext peer, DropCommitMessage msg)
        {
            var pid = CanonicalPlayer(peer.PeerId, msg.PlayerId);
            var key = new DropTokenKey(pid, msg.LocalDropToken);
            if (localDropTokenSeen.TryGetValue(key, out var savedAck))
            {
                runtime.Queue(pid, ProtocolMessageType.DropCommitAck, savedAck);
                return;
            }
            if (msg.PlayerInventoryRevision <= GetLastAcceptedPlayerRev(pid)) return;
            runtime.SyncHealth.IncDropCommitRecv();
            runtime.log?.LogInfo($"[DROP-COMMIT-RECV] peer={pid} token=0x{msg.LocalDropToken:X8} type={msg.ItemType} x{msg.Amount} rev={msg.PlayerInventoryRevision}");
            var ent = runtime.RuntimeEntities;
            var rid = ent != null ? ent.CreateAndRegisterFromDropCommit(msg, pid) : default(EntityId);
            if (rid.Value == 0) return;
            if (msg.BackpackAfter != null && msg.HotbarAfter != null && msg.BackpackAfter.Length > 0)
            {
                if (msg.PlayerInventoryRevision > GetLastAcceptedPlayerRev(pid))
                {
                    lastAcceptedPlayerInventoryRevision[pid] = msg.PlayerInventoryRevision;
                    runtime.Players.RebuildInventoryFromSnapshot(pid, msg.BackpackAfter, msg.HotbarAfter, msg.PlayerInventoryRevision);
                }
            }
            var ack = new DropCommitAckMessage(msg.LocalDropToken, rid.Value, rid.IsPersistent);
            if (localDropTokenSeen.Count >= 1024) localDropTokenSeen.Remove(localDropTokenSeen.Keys.First());
            localDropTokenSeen[key] = ReplicationProtocolCodec.Encode(ack);
            runtime.Queue(peer.PeerId, ProtocolMessageType.DropCommitAck, localDropTokenSeen[key]);
            // Reliable ordering lets the owner adopt by token before a fallback spawn.
            ent!.QueueDropFallback(pid, rid.Value);
            runtime.log?.LogInfo($"[DROP-SPAWN] peer={pid} token=0x{msg.LocalDropToken:X8} runtime=0x{rid.Value:X8} sent spawn and DropCommitAck.");
        }
    }

#if !TOGETHER
    private sealed class ClientTestHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public ClientTestHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        // Register test controls only in test mode.
        public bool Handles(ProtocolMessageType type) => type == ProtocolMessageType.TestControl && runtime.TestAgent != null;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            var agent = runtime.TestAgent;
            if (agent == null) return;
            var msg = ReplicationProtocolCodec.DecodeTestControl(envelope.Payload);
            agent.Trace.Log("TEST-IN", $"kind={msg.Kind} phase={msg.Phase}");
            agent.EnqueueTestControl(msg);
            runtime.TestCoordinator?.OnTestControl(msg);
        }
    }
#endif

    private sealed class HostRescueHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public HostRescueHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) => type == ProtocolMessageType.RescueRequest || type == ProtocolMessageType.InstanceVote;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            if (envelope.MessageType == ProtocolMessageType.InstanceVote)
            {
                runtime.AcceptEntryVote(peer.PeerId, InstanceMessage.Decode(envelope.Payload));
                return;
            }
            var rescue = ReplicationProtocolCodec.DecodeRescueRequest(envelope.Payload);
            if (rescue.PlayerId != peer.PeerId) throw new InvalidDataException("Rescue request player id mismatch.");
            runtime.Combat.HandleRescueIntent(peer.PeerId, rescue.Cancel);
        }
    }

    // Client handlers.
    private sealed class ClientCommitHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public ClientCommitHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            !runtime.IsHost && (type == ProtocolMessageType.DropCommitAck || type == ProtocolMessageType.PickupReconcile || type == ProtocolMessageType.ContainerCommitAck || type == ProtocolMessageType.ContainerReconcile || type == ProtocolMessageType.TransactionReconcile);

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            try
            {
                if (envelope.MessageType == ProtocolMessageType.DropCommitAck)
                {
                    var ack = ReplicationProtocolCodec.DecodeDropCommitAck(envelope.Payload);
                    if (runtime.RuntimeEntities.Registry.TryGet(ack.RuntimeEntityId, out _)) return;
                    var inv = runtime.TakePendingLocalDropByToken(ack.LocalDropToken, null);
                    if (inv == null) { runtime.log?.LogWarning($"[DROP-ACK] No pending local object for token=0x{ack.LocalDropToken:X8}."); return; }
                    var rid = new EntityId(ack.RuntimeEntityId, ack.Persistent);
                    if (!runtime.RuntimeEntities.AdoptLocalDrop(rid, inv)) return;
                    runtime.log?.LogInfo($"[DROP-MIRROR-BIND] Reusing local object token=0x{ack.LocalDropToken:X8} as runtime proxy 0x{ack.RuntimeEntityId:X8}.");
                    runtime.SyncHealth.IncDropCommitSent(); // Count drop commits.
                }
                else if (envelope.MessageType == ProtocolMessageType.PickupReconcile)
                {
                    var state = ReplicationProtocolCodec.DecodePlayerInventoryState(envelope.Payload);
                    ApplyPlayerInventory(state);
                    runtime.log?.LogWarning($"[PICKUP-RECONCILE] Received authoritative inventory rev={state.Revision} after conflict.");
                }
                else if (envelope.MessageType == ProtocolMessageType.ContainerCommitAck)
                {
                    var ack = ReplicationProtocolCodec.DecodeContainerCommitAck(envelope.Payload);
                    var cid = new EntityId(ack.ContainerValue, ack.ContainerPersistent);
                    // Cache the host's revision as the basis for the next commit.
                    runtime.SeedClientContainerRevision(cid, ack.NewRevision);
                    runtime.log?.LogInfo($"[TX-ACK] container=0x{ack.ContainerValue:X8} rev={ack.NewRevision} cached.");
                    runtime.SyncHealth.IncContainerTxAck();
                }
                else if (envelope.MessageType == ProtocolMessageType.ContainerReconcile)
                {
                    var recon = ReplicationProtocolCodec.DecodeContainerReconcile(envelope.Payload);
                    var cid = new EntityId(recon.ContainerValue, recon.ContainerPersistent);
                    // Apply container contents and revision together.
                    var state = new InventoryStateMessage(recon.ContainerValue, recon.ContainerPersistent, recon.CanonicalRevision, recon.CanonicalSlots);
                    runtime.replication.Apply(state);
                    runtime.SeedClientContainerRevision(cid, recon.CanonicalRevision);
                    runtime.log?.LogWarning($"[CONTAINER-RECONCILE] container=0x{recon.ContainerValue:X8} canonicalRev={recon.CanonicalRevision} applied and cached.");
                    runtime.SyncHealth.IncContainerTxReconcile();
                }
                else if (envelope.MessageType == ProtocolMessageType.TransactionReconcile)
                {
                    var tr = ReplicationProtocolCodec.DecodeTransactionReconcile(envelope.Payload);
                    runtime.log?.LogWarning($"[TRANSACTION-RECONCILE] tid={tr.TransactionId} containers={tr.Containers.Length} playerRev={tr.PlayerInventoryRevision} rolled back under remote replay.");
                    foreach (var c in tr.Containers)
                    {
                        var cid = new EntityId(c.ContainerValue, c.ContainerPersistent);
                        var state = new InventoryStateMessage(c.ContainerValue, c.ContainerPersistent, c.CanonicalRevision, c.CanonicalSlots);
                        runtime.replication.Apply(state);
                        runtime.SeedClientContainerRevision(cid, c.CanonicalRevision);
                    }
                    // Use PlayerInventoryState when applying a player snapshot.
                    if (tr.PlayerId == runtime.LocalPeerId && (tr.Backpack.Length > 0 || tr.Hotbar.Length > 0))
                        ApplyPlayerInventory(new PlayerInventoryStatePayload(tr.Backpack, tr.Hotbar, tr.PlayerInventoryRevision, tr.PlayerId));
                    runtime.SyncHealth.IncContainerTxReconcile();
                }
            }
            catch (Exception error) { runtime.log?.LogWarning($"[CLIENT-COMMIT] handle failed type={envelope.MessageType}: {error.Message}"); }
        }
    }

    private sealed class ClientSaveHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public ClientSaveHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            type == ProtocolMessageType.SaveTransferManifest || type == ProtocolMessageType.SaveTransferChunk;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            if (envelope.MessageType == ProtocolMessageType.SaveTransferManifest)
            {
                runtime.SaveState.BeginSaveReceive(ReplicationProtocolCodec.DecodeSaveTransferManifest(envelope.Payload));
                runtime.log?.LogInfo($"Receiving save: {runtime.SaveState.PendingSaveManifest.TotalBytes} bytes in {runtime.SaveState.PendingSaveManifest.ChunkCount} chunks.");
            }
            else runtime.ReceiveSaveChunk(ReplicationProtocolCodec.DecodeSaveTransferChunk(envelope.Payload));
        }
    }

    private sealed class ClientSnapshotHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public ClientSnapshotHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            type == ProtocolMessageType.WorldSnapshotManifest || type == ProtocolMessageType.WorldSnapshotChunk
            || type == ProtocolMessageType.EntityBindingManifest || type == ProtocolMessageType.EntityBindingChunk;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            if (envelope.MessageType == ProtocolMessageType.EntityBindingManifest)
            {
                var bindingManifest = ReplicationProtocolCodec.DecodeEntityBindingManifest(envelope.Payload);
                if (!string.Equals(bindingManifest.Scene, runtime.CurrentScene, StringComparison.Ordinal))
                {
                    runtime.FailClient("BINDING_SCENE_MISMATCH", new InvalidDataException($"Binding manifest scene mismatch: host={bindingManifest.Scene} client={runtime.CurrentScene}."));
                    return;
                }
                runtime.BeginBindingReceive(bindingManifest);
            }
            else if (envelope.MessageType == ProtocolMessageType.EntityBindingChunk)
                runtime.ReceiveBindingChunk(ReplicationProtocolCodec.DecodeEntityBindingChunk(envelope.Payload));
            else if (envelope.MessageType == ProtocolMessageType.WorldSnapshotManifest)
            {
                var manifest = ReplicationProtocolCodec.DecodeWorldSnapshotManifest(envelope.Payload);
                runtime.SaveState.BeginSnapshotReceive(manifest);
                runtime.log?.LogInfo($"Receiving world snapshot: {manifest.TotalBytes} bytes in {manifest.ChunkCount} chunks.");
            }
            else runtime.ReceiveSnapshotChunk(ReplicationProtocolCodec.DecodeWorldSnapshotChunk(envelope.Payload));
        }
    }

    private sealed class ClientEntityHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public ClientEntityHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            type == ProtocolMessageType.EntityDelta || type == ProtocolMessageType.InventoryState ||
            type == ProtocolMessageType.RuntimeEntitySpawn || type == ProtocolMessageType.RuntimeEntityDespawn ||
            type == ProtocolMessageType.SnapshotCatchUpBatch ||
            type == ProtocolMessageType.ActionExecuted ||
            type == ProtocolMessageType.WorldEventFired || type == ProtocolMessageType.FlagBoolChanged ||
            type == ProtocolMessageType.FlagIntChanged || type == ProtocolMessageType.ClockState ||
            type == ProtocolMessageType.RainState || type == ProtocolMessageType.PresentationEvent;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            switch (envelope.MessageType)
            {
                case ProtocolMessageType.SnapshotCatchUpBatch:
                    if (!peer.FromHost) throw new InvalidDataException("unexpected client catch-up batch");
                    runtime.ReceiveCatchUp(envelope.Payload);
                    break;
                case ProtocolMessageType.EntityDelta:
                {
                    try
                    {
                        var delta = ReplicationProtocolCodec.DecodeEntityDelta(envelope.Payload);
                        if (runtime.clientSession?.Session.Lifecycle.State == ConnectionState.Ready && delta.Scene == runtime.CurrentScene)
                        {
                            runtime.replication.Apply(delta.Entities, false);
                            runtime.replication.ApplyDespawns(delta.Despawns);
                        }
                    }
                    catch (Exception error) { runtime.log?.LogError($"Client entity delta handler failed: {error}"); }
                    break;
                }
                case ProtocolMessageType.InventoryState:
                {
                    try
                    {
                    var inventory = ReplicationProtocolCodec.DecodeInventoryState(envelope.Payload);
                    var id = new EntityId(inventory.Value, inventory.Persistent);
                    if (runtime.replication.TryGetInventoryState(id, out var local))
                    {
                        if (inventory.Revision < local.Revision)
                        {
                            var taken = DarkwoodContainerTakePatch.DrainPendingTakes(id);
                            if (taken.Count > 0)
                            {
                                foreach (var item in taken) DarkwoodInventoryAdapter.RemoveFromPlayerInventory(item.Type, item.Amount);
                                runtime.log?.LogWarning($"Container conflict id={inventory.Value:X16}. Reverted {taken.Count} withdrawn item types and restored revision {inventory.Revision}.");
                            }
                        }
                        else DarkwoodContainerTakePatch.ClearPendingTakes(id);
                    }
                    if (!runtime.replication.Apply(inventory))
                    {
                        runtime.missingEntities.Add(new EntityId(inventory.Value, inventory.Persistent));
                        runtime.log?.LogWarning($"Waiting for missing runtime container id={inventory.Value:X16} name={inventory.Name} to spawn.");
                    }
                    else runtime.SeedClientContainerRevision(id, runtime.replication.GetContainerRevision(id));
                    }
                    catch (Exception error) { runtime.log?.LogError($"Client inventory state handler failed: {error}"); }
                    break;
                }
                case ProtocolMessageType.RuntimeEntitySpawn:
                {
                    var spawn = ReplicationProtocolCodec.DecodeRuntimeEntitySpawn(envelope.Payload);
                    if (runtime.clientSession?.Session.Lifecycle.State == ConnectionState.Ready && spawn.Scene == runtime.CurrentScene)
                        runtime.RuntimeEntities.HandleSpawn(spawn); // The service owns mirror creation.
                    break;
                }
                case ProtocolMessageType.RuntimeEntityDespawn:
                {
                    var despawn = ReplicationProtocolCodec.DecodeRuntimeEntityDespawn(envelope.Payload);
                    if (runtime.clientSession?.Session.Lifecycle.State == ConnectionState.Ready)
                        runtime.RuntimeEntities.HandleDespawn(despawn); // The service owns mirror disposal.
                    break;
                }
                case ProtocolMessageType.ActionExecuted:
                {
                    // Replay the host action once.
                    try { runtime.Actions?.HandleReceived(runtime, envelope.Payload); }
                    catch (Exception error) { runtime.log?.LogError($"Client action handler failed: {error}"); }
                    break;
                }
                case ProtocolMessageType.WorldEventFired:
                {
                    try { runtime.ClientApplyWorldEventFired(ReplicationProtocolCodec.DecodeWorldEventFired(envelope.Payload)); }
                    catch (Exception error) { runtime.log?.LogWarning($"Client world event handler failed: {error.Message}"); }
                    break;
                }
                case ProtocolMessageType.FlagBoolChanged:
                {
                    try { runtime.ClientApplyFlag(ReplicationProtocolCodec.DecodeFlagBoolChanged(envelope.Payload)); }
                    catch (Exception error) { runtime.log?.LogWarning($"Client flag handler failed: {error.Message}"); }
                    break;
                }
                case ProtocolMessageType.FlagIntChanged:
                {
                    try { runtime.ClientApplyFlag(ReplicationProtocolCodec.DecodeFlagIntChanged(envelope.Payload)); }
                    catch (Exception error) { runtime.log?.LogWarning($"Client flag handler failed: {error.Message}"); }
                    break;
                }
                case ProtocolMessageType.ClockState:
                {
                    try { runtime.ClientApplyClock(ReplicationProtocolCodec.DecodeClockState(envelope.Payload)); }
                    catch (Exception error) { runtime.log?.LogWarning($"Client clock handler failed: {error.Message}"); }
                    break;
                }
                case ProtocolMessageType.RainState:
                {
                    try { runtime.ClientApplyRain(ReplicationProtocolCodec.DecodeRainState(envelope.Payload)); }
                    catch (Exception error) { runtime.log?.LogWarning($"Client rain handler failed: {error.Message}"); }
                    break;
                }
                case ProtocolMessageType.PresentationEvent:
                {
                    try { runtime.ClientApplyPresentation(ReplicationProtocolCodec.DecodePresentationEvent(envelope.Payload)); }
                    catch (Exception error) { runtime.log?.LogWarning($"Client presentation handler failed: {error.Message}"); }
                    break;
                }
            }
        }
    }

    private sealed class ClientPlayerHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public ClientPlayerHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            type == ProtocolMessageType.PlayerPose || type == ProtocolMessageType.PlayerHealth || type == ProtocolMessageType.PlayerInventoryState;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            if (envelope.MessageType == ProtocolMessageType.PlayerPose)
                runtime.Players.RemotePlayers.Apply(ReplicationProtocolCodec.DecodePlayerPose(envelope.Payload), runtime.clientSession?.PeerId ?? -1);
            else if (envelope.MessageType == ProtocolMessageType.PlayerHealth)
                runtime.Combat.ApplyIncomingPlayerHealth(ReplicationProtocolCodec.DecodePlayerHealth(envelope.Payload));
            else
            {
                var state = ReplicationProtocolCodec.DecodePlayerInventoryState(envelope.Payload);
                if (state.PlayerId == 0 || state.PlayerId == runtime.LocalPeerId) ApplyPlayerInventory(state);
                else runtime.Players.RebuildInventoryFromSnapshot(state.PlayerId, state.Backpack, state.Hotbar, state.Revision);
            }
        }
    }

    private sealed class ClientLifecycleHandlers : INetworkMessageHandler
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public ClientLifecycleHandlers(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

        public bool Handles(ProtocolMessageType type) =>
            type == ProtocolMessageType.InstanceState || type == ProtocolMessageType.WorldFlow || type == ProtocolMessageType.SceneChange || type == ProtocolMessageType.ActionResult ||
            type == ProtocolMessageType.ActionRejected || type == ProtocolMessageType.RescueProgress ||
            type == ProtocolMessageType.AllDowned || type == ProtocolMessageType.GuestProfile ||
            type == ProtocolMessageType.Ready || type == ProtocolMessageType.Error ||
            type == ProtocolMessageType.PlayerAction;

        public void Handle(PeerContext peer, ProtocolEnvelope envelope)
        {
            switch (envelope.MessageType)
            {
                case ProtocolMessageType.InstanceState:
                    runtime.ReceiveEntry(InstanceMessage.Decode(envelope.Payload));
                    break;
                case ProtocolMessageType.WorldFlow:
                    runtime.AcceptFlow(WorldFlowCodec.Decode(envelope.Payload));
                    break;
                case ProtocolMessageType.SceneChange:
                    runtime.RequestChapter(ReplicationProtocolCodec.DecodeSceneChange(envelope.Payload).Scene);
                    break;
                case ProtocolMessageType.ActionResult: runtime.HandleActionResult(ReplicationProtocolCodec.DecodeActionResult(envelope.Payload)); break;
                case ProtocolMessageType.ActionRejected: runtime.HandleActionRejected(ReplicationProtocolCodec.DecodeActionRejected(envelope.Payload)); break;
                case ProtocolMessageType.RescueProgress: runtime.Combat.HandleRescueProgress(ReplicationProtocolCodec.DecodeRescueProgress(envelope.Payload)); break;
                case ProtocolMessageType.AllDowned: runtime.Combat.HandleAllDowned(); break;
                case ProtocolMessageType.GuestProfile:
                {
#if TOGETHER
                    var profile = DarkwoodTogether.Fix.ExtractCharacter(envelope.Payload, out var growth);
#else
                    var profile = ReplicationProtocolCodec.DecodeGuestProfile(envelope.Payload);
#endif
                    var lifecycle = runtime.clientSession?.Session.Lifecycle.State;
                    if (lifecycle != ConnectionState.ApplyingSnapshot && lifecycle != ConnectionState.Ready)
                        throw new InvalidDataException("Guest profile arrived outside the joining phase.");
#if TOGETHER
                    DarkwoodTogether.Fix.SeedCharacter(profile, growth);
#endif
                    runtime.Players.ApplyGuestProfile(profile);
#if TOGETHER
                    DarkwoodTogether.Fix.ResizedGuest(profile);
#endif
                    runtime.SeedLocalInventoryRevision(runtime.LocalPeerId, profile.Inventory.Revision);
                    // Clear stale cursor and UI state after applying the host profile, then report the actual capacity.
                    try { DarkwoodAdapterRuntime.ClearHeldItem(); var pl = global::Player.Instance; if (pl != null) pl.refreshRecipes(); } catch (Exception) { }
                    try
                    {
                        var topo = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
                        if (runtime.clientSession != null) runtime.clientSession.Send(ProtocolMessageType.PlayerInventoryState, ReplicationProtocolCodec.Encode(topo));
                        runtime.log?.LogInfo($"[INV-BOOTSTRAP] Reported capacity after guest profile load: backpack={topo.Backpack.Length} hotbar={topo.Hotbar.Length}.");
                    }
                    catch (Exception) { }
                    if (runtime.clientSession != null)
                    {
                        runtime.clientSession.Send(ProtocolMessageType.GuestProfileApplied, Array.Empty<byte>());
                        runtime.log?.LogInfo("[INV-BOOTSTRAP] Acknowledged host profile. Local save contents excluded.");
                    }
                    break;
                }
                case ProtocolMessageType.PlayerAction:
                {
                    var pa = ReplicationProtocolCodec.DecodePlayerAction(envelope.Payload);
                    runtime.log?.LogInfo($"[EVENT] Received player action: {pa.Action}");
                    break;
                }
                case ProtocolMessageType.Ready:
                {
                    var ready = ReplicationProtocolCodec.DecodeReady(envelope.Payload);
                    if (ready.Scene != runtime.CurrentScene || ready.RegistryDigest != runtime.SaveState.PendingSnapshotManifest.RegistryDigest)
                        throw new InvalidDataException("The host confirmed a different world snapshot.");
                    if (runtime.SaveState.IsSnapshotReady) break;
                    if (runtime.clientSession?.Session.Lifecycle.State != ConnectionState.ApplyingSnapshot ||
                        runtime.clientCatchUp == null || runtime.clientCatchUp.Failed || runtime.clientCatchUp.BatchCount == 0 ||
                        runtime.clientCatchUp.SnapshotId != runtime.SaveState.PendingSnapshotManifest.SnapshotId)
                        throw new InvalidDataException("Ready before successful catch-up");
                    runtime.SaveState.MarkSnapshotReady();
                    runtime.SaveState.ClearSnapshotApplied();
                    runtime.SaveState.SetProgress("Multiplayer ready");
                    if (runtime.clientSession?.Session.Lifecycle.State == ConnectionState.ApplyingSnapshot)
                        runtime.clientSession.Session.Lifecycle.MoveTo(ConnectionState.Ready);
                    // Report all slot counts when entering Ready so the first interaction uses the correct inventory layout.
                    try {
                        var runtime2 = runtime;
                        var pl = global::Player.Instance;
                        if (runtime2.clientSession != null && pl != null && pl.Inventory != null && pl.Inventory.slots != null && pl.Hotbar != null)
                        {
                            var topo = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
                            runtime2.clientSession.Send(ProtocolMessageType.PlayerInventoryState, ReplicationProtocolCodec.Encode(topo));
                            runtime.log?.LogInfo($"[PLAYER-INV] Reported capacity when ready: backpack={topo.Backpack.Length} hotbar={topo.Hotbar.Length}.");
                        }
                    } catch (Exception error) { runtime.log?.LogWarning($"[PLAYER-INV] Failed to report capacity when ready: {error.Message}"); }
                    runtime.log?.LogInfo($"Client ready in scene {ready.Scene} with registry digest {ready.RegistryDigest}.");
                    break;
                }
                case ProtocolMessageType.Error:
                {
                    var error = ReplicationProtocolCodec.DecodeError(envelope.Payload);
                    var code = error.Code == "SCENE_MISMATCH" || error.Code == "RESYNC_REQUIRED" || error.Code == "HOST_HANDLER_FAILED"
                        ? error.Code : "HOST_HANDLER_FAILED";
                    runtime.FailClient(code, new InvalidDataException($"Host error {error.Code}: {error.Detail}"));
                    break;
                }
            }
        }
    }
}
