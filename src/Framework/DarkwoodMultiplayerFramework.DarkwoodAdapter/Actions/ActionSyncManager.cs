using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter.World;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions;

/// <summary>
/// The host runs each action once. Clients replay side effects under ApplyingRemote and deduplicate by entity, action and tick.
/// </summary>
public sealed class ActionSyncManager
{
    /// <summary>Registered action keys.</summary>
    public static class Keys
    {
        public const byte Construct = 4;
        public const byte GeneratorToggle = 1; // Replay generator power changes through the native power network.
        public const byte DoorToggle = 2;      // Replay door movement through openClose.
        public const byte LampToggle = 3;      // Mirror the light switch immediately.
    }

    /// <summary>A host action with client-side replay.</summary>
    public interface IWorldObjectAction
    {
        byte ActionKey { get; }
        /// <summary>Execute once on the host before broadcasting ActionExecuted.</summary>
        void ExecuteHost(DarkwoodAdapterRuntime runtime, EntityId id, byte[] param);
        /// <summary>Replay the original function on clients while ApplyingRemote is set.</summary>
        void Replay(DarkwoodAdapterRuntime runtime, Component target, byte[] param);
    }

    private readonly Dictionary<byte, IWorldObjectAction> actions = new Dictionary<byte, IWorldObjectAction>();
    private readonly HashSet<(ulong Value, bool Persistent, byte Key, long Tick)> recent = new HashSet<(ulong, bool, byte, long)>();
    private readonly Queue<(ulong Value, bool Persistent, byte Key, long Tick)> recentOrder = new Queue<(ulong, bool, byte, long)>();
    private const int RecentCapacity = 256;

    public void Register(IWorldObjectAction action)
    {
        if (action == null) return;
        actions[action.ActionKey] = action;
    }

    public bool IsRegistered(byte key) => actions.ContainsKey(key);

    /// <summary>Run a registered action and notify all ready peers.</summary>
    public bool HostExecuteAndBroadcast(DarkwoodAdapterRuntime runtime, EntityId id, byte actionKey, byte[] param, int actorId = 0)
    {
        if (runtime == null || !runtime.IsHost) return false;
        if (!actions.TryGetValue(actionKey, out var action)) { runtime.log?.LogWarning($"[ACTION] Host rejected unknown action key {actionKey}."); return false; }
        try { action.ExecuteHost(runtime, id, param); }
        catch (Exception error) { runtime.log?.LogError($"[ACTION] Host action failed key={actionKey} id={id} error={error}"); return false; }
        var tick = runtime.replication.AllocateRevision();
        var payload = ReplicationProtocolCodec.Encode(new ActionExecutedMessage(id.Value, id.IsPersistent, actionKey, param, (long)tick, actorId));
        foreach (var pid in runtime.ReadyPeersSnapshot) runtime.Queue(pid, ProtocolMessageType.ActionExecuted, payload);
        runtime.log?.LogInfo($"[ACTION] Host executed and broadcast key={actionKey} id={id} tick={tick} peers={runtime.ReadyPeersSnapshot.Length}");
        return true;
    }

    /// <summary>Deduplicate, resolve the target and replay under ApplyingRemote.</summary>
    public bool HandleReceived(DarkwoodAdapterRuntime runtime, byte[] payload)
    {
        if (runtime == null) return false;
        ActionExecutedMessage message;
        try { message = ReplicationProtocolCodec.DecodeActionExecuted(payload); }
        catch (Exception error) { runtime.log?.LogWarning($"[ACTION] Failed to decode ActionExecuted: {error.Message}"); return false; }
        var dedupKey = (message.EntityValue, message.Persistent, message.ActionKey, message.Tick);
        if (recent.Contains(dedupKey)) return true; // Already applied.
        Remember(dedupKey);
        if (message.ActionKey == Keys.Construct && message.ActorId == runtime.LocalPeerId) return true;
        if (!actions.TryGetValue(message.ActionKey, out var action))
        {
            // An older client may not know this key. The next state update reconciles it.
            runtime.log?.LogInfo($"[ACTION] Unknown action key={message.ActionKey} entity=({message.EntityValue:X16},{message.Persistent}) tick={message.Tick}");
            return false;
        }
        var id = new EntityId(message.EntityValue, message.Persistent);
        Component? component = null;
        WorldEntityBinding? binding = null;
        var hasAny = runtime.replication.TryGetComponent(id, out component);
        if (!hasAny) hasAny = runtime.replication.TryGetBinding(id, out binding);
        if (!hasAny)
        {
            runtime.log?.LogWarning($"[ACTION] Missing target key={message.ActionKey} id={id}. Waiting for state reconciliation.");
            return false;
        }
        if (component == null && binding != null) { try { component = binding.Primary; } catch { } }
        if (component == null) return false;
        try
        {
            runtime.replication.BeginRemoteApply();
            action.Replay(runtime, component, message.Param);
        }
        catch (Exception error) { runtime.log?.LogWarning($"[ACTION] Replay failed key={message.ActionKey} id={id} error={error.Message}"); }
        finally { runtime.replication.EndRemoteApply(); }
        runtime.log?.LogInfo($"[ACTION] Replay complete key={message.ActionKey} id={id} tick={message.Tick}");
        return true;
    }

    /// <summary>Broadcast an action whose side effects already ran on the host.</summary>
    public bool BroadcastExecuted(DarkwoodAdapterRuntime runtime, EntityId id, byte actionKey, byte[] param, int actorId = 0)
    {
        if (runtime == null || !runtime.IsHost || runtime.IsQuitting) return false;
        if (!actions.ContainsKey(actionKey)) { runtime.log?.LogWarning($"[ACTION] Skipped unknown action key={actionKey}."); return false; }
        var tick = runtime.replication.AllocateRevision();
        var payload = ReplicationProtocolCodec.Encode(new ActionExecutedMessage(id.Value, id.IsPersistent, actionKey, param, (long)tick, actorId));
        foreach (var pid in runtime.ReadyPeersSnapshot) runtime.Queue(pid, ProtocolMessageType.ActionExecuted, payload);
        runtime.log?.LogInfo($"[ACTION] Host sent key={actionKey} id={id} tick={tick} peers={runtime.ReadyPeersSnapshot.Length}");
        return true;
    }

    private void Remember((ulong Value, bool Persistent, byte Key, long Tick) key)
    {
        recent.Add(key);
        recentOrder.Enqueue(key);
        while (recentOrder.Count > RecentCapacity)
        {
            var old = recentOrder.Dequeue();
            recent.Remove(old);
        }
    }
}
