using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using DarkwoodMultiplayerFramework.Actions;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Entities;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;


namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    internal void BroadcastInventory(InventoryStateMessage inventory, int exceptPeer = -1){var payload=ReplicationProtocolCodec.Encode(inventory);JoinRecordInventory(inventory,payload);foreach(var readyPeer in readyPeers.ToArray())if (readyPeer != exceptPeer) Queue(readyPeer,ProtocolMessageType.InventoryState,payload);}

    private static DarkwoodInventorySlot[] ToDarkwoodSlots(InventorySlotWire[] slots)
    {
        var result = DarkwoodEntityStateAdapter.ToDarkwoodSlots(slots);
        return result;
    }

    /// <summary>Track requests already retried after reconciliation to prevent loops.</summary>
    private readonly HashSet<Guid> resyncedDropRequests = new HashSet<Guid>();

#if !TOGETHER
    // Before bootstrap completes, accept capacity only. Previous save contents must never enter the host mirror.
    public void RunInventoryBootstrapSelfCheck(int peer)
    {
        try
        {
            if (peer <= 0 || !Players.TryGetInventory(peer, out _)) return; // Peer zero is local.
            var stale = new PlayerInventoryStatePayload(
                new[] { new InventorySlotWire("rag", 99, 1f, 0, false) },
                Array.Empty<InventorySlotWire>());
            Players.RebuildInventoryTopologyOnly(peer, stale);
            bool pass;
            if (!Players.TryGetInventory(peer, out var after)) pass = false;
            else
            {
                bool hasRag = after.TryPeek(false, 0, -1, out var s0) && s0.Type == "rag";
                pass = !hasRag; // The test item must be absent.
            }
            log?.LogInfo($"[SELFTEST-BOOTSTRAP] B(stale inventory isolation)={(pass ? "PASS" : "FAIL - stale guest contents reached the host mirror")} peer={peer}");
        }
        catch (Exception error) { log?.LogWarning($"[SELFTEST-BOOTSTRAP] Bootstrap isolation check failed: {error.Message}"); }
    }
#endif

    private void HandleActionRejected(ActionRejectedMessage rejected)
    {
        if(!pendingActions.TryGetValue(rejected.RequestId,out var request))return;
        pendingActions.Remove(rejected.RequestId);
        pendingWeapons.Remove(rejected.RequestId);
        log?.LogWarning($"Host rejected request {rejected.RequestId}: {rejected.ErrorCode} (host revision {rejected.CurrentRevision}).");
        // A disagreement about the held item requires cursor reconciliation.
        if ((rejected.ErrorCode == "NOT_HOLDING" || rejected.ErrorCode == "ALREADY_HOLDING")
            && (request.Kind == ActionKindWire.DropItem || request.Kind == ActionKindWire.HeldToInventory
                || request.Kind == ActionKindWire.ContainerGrab || request.Kind == ActionKindWire.PlayerGrab
                || request.Kind == ActionKindWire.Pickup))
        {
            var before = Singleton<Controller>.Instance;
            if (before != null && !InvItemClass.isNull(before.pickedUpItem))
            {
                DarkwoodAdapterRuntime.LogMessage($"[HELD-DESYNC] host=Empty client={before.pickedUpItem.type} x{before.pickedUpItem.amount} reason={rejected.ErrorCode} action=reconcile-clear");
                ClearHeldItem();
                try { var pl = Player.Instance; if (pl != null) pl.refreshRecipes(); } catch (Exception) { }
            }
            // Report the actual inventory to reconcile the host mirror.
            if (clientSession != null && request.Kind != ActionKindWire.ContainerGrab)
            {
                try { var topo = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory(); clientSession.Send(ProtocolMessageType.PlayerInventoryState, ReplicationProtocolCodec.Encode(topo)); } catch (Exception) { }
            }
        }
        Player.Instance?.displayMessage("Host rejected the action: "+rejected.ErrorCode);

        // A slot rejection can follow local crafting or looting. Send the actual inventory before retrying.
        if (IsInventoryDriftError(rejected.ErrorCode) && !resyncedDropRequests.Contains(rejected.RequestId)
            && (request.Kind == ActionKindWire.DropItem || request.Kind == ActionKindWire.ContainerTake
                || request.Kind == ActionKindWire.ContainerPut || request.Kind == ActionKindWire.Pickup))
        {
            try
            {
                var state = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
                clientSession?.Send(ProtocolMessageType.PlayerInventoryState, ReplicationProtocolCodec.Encode(state));
                pendingActions[rejected.RequestId] = request;
                clientSession?.Send(ProtocolMessageType.ActionRequest, ReplicationProtocolCodec.Encode(request));
                resyncedDropRequests.Add(rejected.RequestId);
                log?.LogInfo($"Reported current inventory and retried {request.Kind} ({rejected.RequestId}).");
            }
            catch (Exception error)
            {
                log?.LogWarning($"Inventory reconciliation failed: {error.Message}");
            }
        }
    }

    private static bool IsInventoryDriftError(string code) =>
        code == "PLAYER_SLOT_EMPTY" || code == "INSUFFICIENT_AMOUNT" || code == "SLOT_OUT_OF_RANGE"
        || code == "INVALID_AMOUNT" || code == "INVENTORY_FULL";

    private void SendInventory(int peer,InventoryStateMessage inventory)=>Queue(peer,ProtocolMessageType.InventoryState,ReplicationProtocolCodec.Encode(inventory));

    internal void Queue(int peer,ProtocolMessageType type,byte[] payload,string transferLabel="",int chunkIndex=-1,int chunkCount=0){if(!outgoing.TryGetValue(peer,out var queue))outgoing[peer]=queue=new Queue<OutgoingPacket>();queue.Enqueue(new OutgoingPacket{Type=type,Payload=payload,TransferLabel=transferLabel,ChunkIndex=chunkIndex,ChunkCount=chunkCount});}

    /// <summary>Map message types to logical channels. The current transport is reliable.</summary>
    private static TransportChannel ChannelFor(ProtocolMessageType type)
    {
        switch(type)
        {
            case ProtocolMessageType.PlayerPose:
            case ProtocolMessageType.EntityDelta:
                return TransportChannel.Realtime;
            case ProtocolMessageType.SaveTransferManifest:
            case ProtocolMessageType.SaveTransferChunk:
            case ProtocolMessageType.WorldSnapshotManifest:
            case ProtocolMessageType.WorldSnapshotChunk:
                return TransportChannel.Bulk;
            case ProtocolMessageType.ClientHello:
            case ProtocolMessageType.HandshakeReject:
            case ProtocolMessageType.WorldFlow:
            case ProtocolMessageType.SceneChange:
            case ProtocolMessageType.Error:
                return TransportChannel.Control;
            default:
                return TransportChannel.ReliableGameplay;
        }
    }
    private void PumpOutgoing()
    {
        if(hostSession==null)return;
        foreach(var peer in outgoing.Keys.ToArray())
        {
            var queue=outgoing[peer];var normalBudget=16;var bulkSent=false;
            while(queue.Count>0&&normalBudget>0)
            {
                var next=queue.Peek();
                // Send at most one save/snapshot block per rendered frame. This
                // keeps Telepathy's writer queue bounded on slower Radmin links.
#if TOGETHER
                if (next.IsBulk && (bulkSent || DarkwoodTogether.Fix.HoldBulk(peer))) break;
#else
                if(next.IsBulk&&bulkSent)break;
#endif
                var p=queue.Dequeue();
                try
                {
                    hostSession.SendMessage(peer,p.Type,p.Payload,ChannelFor(p.Type));
                }
                catch(Exception error)
                {
                    // Close stale TCP connections after a write timeout to unblock broadcasts.
                    log?.LogWarning($"Cannot send to player {peer}: {error.Message}. Closing the session.");
                    outgoing.Remove(peer);
                    OnPeerDisconnected(peer);
                    break;
                }
                if(p.IsBulk)
                {
                    bulkSent=true;
                    var sent=p.ChunkIndex+1;var percent=(int)(sent*100f/p.ChunkCount);
                    SaveState.SetProgress(MultiplayerText.Format($"Sending to player {peer}: {MultiplayerText.Select(p.TransferLabel, MultiplayerText.UseEnglish())} {sent}/{p.ChunkCount} ({percent}%)"));
                    var interval=Math.Max(1,p.ChunkCount/10);
                    if(sent==1||sent==p.ChunkCount||(sent%interval)==0)log?.LogInfo(TransferProgress);
                }
                else normalBudget--;
            }
            if(queue.Count==0){outgoing.Remove(peer);}
        }
    }
    private void SendLocalPose()
    {
        if (!DarkwoodPlayerAdapter.TryCapture(out var p) || clientSession == null) return;
        var player = Player.Instance;
        var flags = p.Flags;
        if (DarkwoodDownedPatch.LocalDowned) flags |= PlayerPoseFlags.Downed;
        var pose = new PlayerPoseMessage(clientSession.PeerId, ++poseSequence, p.Scene,
            p.Position.x, p.Position.y, p.Position.z, p.Rotation.x, p.Rotation.y, p.Rotation.z, p.Rotation.w,
            player.maxHealth, flags, p.TorsoClip, p.TorsoFrame, p.LegsClip, p.LegsFrame, CaptureDrag(player));
        clientSession.Send(ProtocolMessageType.PlayerPose, ReplicationProtocolCodec.Encode(pose), TransportChannel.Realtime);
    }
    private void SendHostPose(int peer){if(!DarkwoodPlayerAdapter.TryCapture(out var p))return;var player=Player.Instance;var maxHealth=player!=null?player.maxHealth:100f;var flags=p.Flags;if(DarkwoodDownedPatch.LocalDowned)flags|=PlayerPoseFlags.Downed;Queue(peer,ProtocolMessageType.PlayerPose,ReplicationProtocolCodec.Encode(new PlayerPoseMessage(0,++poseSequence,p.Scene,p.Position.x,p.Position.y,p.Position.z,p.Rotation.x,p.Rotation.y,p.Rotation.z,p.Rotation.w,maxHealth,flags,p.TorsoClip,p.TorsoFrame,p.LegsClip,p.LegsFrame)));}
    private void SendHostPose(){foreach(var peer in readyPeers.ToArray())SendHostPose(peer);}
    private void FailClient(string code,Exception error){if(sessionError.Length>0)return;clientWorldFreshForSession=false;sessionError=code+": "+error.Message;Session.Error=sessionError;log?.LogError($"Standalone DMF session failed [{code}]: {error}");try{clientSession?.Fail(sessionError);}catch{}SetState(ConnectionState.Failed);}
    private string HostKey(){using var sha=System.Security.Cryptography.SHA256.Create();var value=(addressConfig?.Value??"host")+":"+Port;return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value)),0,8).Replace("-","");}
}

