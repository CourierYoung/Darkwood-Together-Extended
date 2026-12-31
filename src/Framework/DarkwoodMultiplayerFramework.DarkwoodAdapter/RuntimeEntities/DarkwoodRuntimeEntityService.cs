using System;
using System.Collections.Generic;
using System.Linq;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Entities;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Manage objects created during play, including drops, enemies and random events.
/// </summary>
public sealed partial class DarkwoodRuntimeEntityService
{
    private readonly DarkwoodAdapterRuntime runtime;
    private readonly RuntimeEntityRegistry registry = new RuntimeEntityRegistry();
    private readonly Dictionary<Inventory, ulong> hostInventories = new Dictionary<Inventory, ulong>();
    private readonly Dictionary<ulong, Transform> clientInventoryMirrors = new Dictionary<ulong, Transform>();
    private readonly Dictionary<Character, ulong> hostEnemies = new Dictionary<Character, ulong>();
    private readonly Dictionary<ulong, Character> clientEnemyMirrors = new Dictionary<ulong, Character>();
    private readonly Dictionary<ulong, RuntimeEntitySpawnMessage> pendingEvents = new Dictionary<ulong, RuntimeEntitySpawnMessage>();
    private readonly Dictionary<ulong, RuntimeEntitySpawnMessage> spawnOrigins = new();
    private readonly RuntimeEventDispatch dispatch = new RuntimeEventDispatch();
    private float nextScan;
    private float lastPoseWarnAt;
    /// <summary>Animation trigger radius in metres on the XZ plane.</summary>
    private const float TriggerRange = 35f;

    public DarkwoodRuntimeEntityService(DarkwoodAdapterRuntime runtime) => this.runtime = runtime;

    public RuntimeEntityRegistry Registry => registry;
    public int PendingEventCount => pendingEvents.Count;

    // Host operations.

    /// <summary>Allocate an ID and register a spawn on the host. Return default elsewhere.</summary>
    public RuntimeEntitySpawnMessage BuildSpawn(RuntimeEntityKind kind, string prototypeId, Vector3 position, Quaternion rotation, byte[]? initialState = null, Inventory? loot = null)
    {
        if (!runtime.Session.IsHost) return default;
        var id = registry.Allocate();
        var message = new RuntimeEntitySpawnMessage(id, kind, prototypeId, runtime.CurrentScene, position.x, position.y, position.z, rotation.x, rotation.y, rotation.z, rotation.w, initialState ?? Array.Empty<byte>(), runtime.serverTick);
#if TOGETHER
        if (loot != null) message = WithLootOwner(message, loot);
#endif
        if (!registry.Register(new RuntimeEntityRecord(id, kind, prototypeId, runtime.CurrentScene, runtime.serverTick)))
            throw new InvalidOperationException("Duplicate runtime allocation");
        spawnOrigins.Add(id, message);
        if (runtime.HasCatchingUpPeers)
        {
            runtime.JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.Spawn, ReplicationProtocolCodec.Encode(message));
            foreach (var peer in runtime.JoiningPeerIds) dispatch.TryMark(id, peer);
        }
        return message;
    }

    /// <summary>Broadcast a spawn and return its ID, or zero on a guest.</summary>
    public ulong BroadcastSpawn(RuntimeEntityKind kind, string prototypeId, Vector3 position, Quaternion rotation, byte[]? initialState = null)
    {
        var message = BuildSpawn(kind, prototypeId, position, rotation, initialState);
        if (message.RuntimeEntityId == 0) return 0;
        // Record recipients so later despawns reach the same peers.
        foreach (var readyPeer in runtime.readyPeers.ToArray())
        {
            dispatch.TryMark(message.RuntimeEntityId, readyPeer);
            SendSpawnTo(readyPeer, message);
            runtime.log?.LogInfo($"[RUNTIME] spawn id={message.RuntimeEntityId} peer={readyPeer} kind={kind} proto={prototypeId}");
        }
        runtime.log?.LogInfo($"[RUNTIME] Spawn broadcast id={message.RuntimeEntityId} kind={kind} tick={runtime.serverTick}.");
        return message.RuntimeEntityId;
    }

    /// <summary>Send despawns only to prior recipients. Ignore unknown IDs.</summary>
    public bool BroadcastDespawn(ulong runtimeEntityId, RuntimeEntityDespawnReason reason)
    {
        if (!runtime.Session.IsHost || !registry.Remove(runtimeEntityId)) return false;
        spawnOrigins.Remove(runtimeEntityId);
        var payload = ReplicationProtocolCodec.Encode(new RuntimeEntityDespawnMessage(runtimeEntityId, runtime.serverTick, reason));
        runtime.JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.Despawn, payload);
        foreach (var readyPeer in runtime.readyPeers.ToArray())
        {
            var wasSent = dispatch.WasSent(runtimeEntityId, readyPeer);
            if (wasSent) runtime.Queue(readyPeer, ProtocolMessageType.RuntimeEntityDespawn, payload);
            runtime.log?.LogInfo($"[RUNTIME] Despawn id={runtimeEntityId} peer={readyPeer} reason={reason} dispatchWasSent={wasSent}");
        }
        dispatch.ClearEvent(runtimeEntityId);
        return true;
    }

    private void SendSpawnTo(int peer, RuntimeEntitySpawnMessage message)
    {
        dispatch.TryMark(message.RuntimeEntityId, peer);
        runtime.Queue(peer, ProtocolMessageType.RuntimeEntitySpawn, ReplicationProtocolCodec.Encode(message));
    }

    /// <summary>Register the host's drop and broadcast it as one operation.
    /// Finish registration and binding before a client can request the item.</summary>
    public ulong RegisterAndBroadcastDroppedItem(Inventory dropped, Vector3 position, Quaternion rotation, byte[]? initialState = null, int originPeer = -1)
    {
        if (!runtime.Session.IsHost || dropped == null) return 0;
        var message = BuildSpawn(RuntimeEntityKind.DroppedItem, "Items/DroppedItem", position, rotation, initialState);
        if (message.RuntimeEntityId == 0) return 0;
        var id = message.RuntimeEntityId;
        // Register the entity, bind its components and begin tracking its lifetime.
        runtime.replication.RegisterBinding(new WorldEntityBinding { Id = new EntityId(id, false), Root = dropped.gameObject, Primary = dropped, Inventory = dropped, Item = dropped.GetComponentInChildren<Item>(), Kind = WorldEntityKind.DroppedItem });
        hostInventories[dropped] = id; // The host now monitors destruction.
        // Record recipients before sending the spawn.
        foreach (var readyPeer in runtime.readyPeers.ToArray())
        {
            dispatch.TryMark(id, readyPeer);
            if (readyPeer != originPeer) SendSpawnTo(readyPeer, message);
            runtime.log?.LogInfo($"[RUNTIME] spawn id={id} peer={readyPeer} kind=DroppedItem proto=Items/DroppedItem");
        }
        runtime.log?.LogInfo($"[RUNTIME] Registered, bound and broadcast drop id={id}. Tracking its lifetime.");
        return id;
    }

    /// <summary>Diagnose cases where the host cannot find a requested entity.</summary>
    public void DumpRuntimeCheck(ulong runtimeId)
    {
        if (!runtime.Session.IsHost) return;
        var id = new EntityId(runtimeId, false);
        var bindingAlive = runtime.replication.TryGetBinding(id, out var binding);
        string rootAlive = "?" , invAlive = "?", itemAlive = "?";
        if (bindingAlive)
        {
            try { rootAlive = (binding.Root != null && (UnityEngine.Object)binding.Root != null) ? "True" : "False"; } catch (Exception) { rootAlive = "False"; }
            try { invAlive = (binding.Inventory != null && (UnityEngine.Object)binding.Inventory != null) ? "True" : "False"; } catch (Exception) { invAlive = "False"; }
            try { itemAlive = (binding.Item != null && (UnityEngine.Object)binding.Item != null) ? "True" : "False"; } catch (Exception) { itemAlive = "False"; }
        }
        bool tracked = false;
        foreach (var kv in hostInventories) if (kv.Value == runtimeId) { tracked = true; break; }
        runtime.log?.LogInfo($"[RUNTIME-CHECK] id={runtimeId} bindingAlive={(bindingAlive ? "True" : "False")} rootAlive={rootAlive} inventoryAlive={invAlive} itemAlive={itemAlive} trackedByLifecycle={tracked}");
    }

    /// <summary>Scan for new and destroyed objects and send nearby events every five seconds.</summary>
    public void TickHost()
    {
        if (!runtime.Session.IsHost || (runtime.readyPeers.Count == 0 && !runtime.HasCatchingUpPeers) || Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + 5f; // Limit expensive scene scans.
        var scanStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var seen = new HashSet<Inventory>();
        var seenEnemies = new HashSet<Character>();
        var seenDropped = new HashSet<Inventory>();
        foreach (var component in runtime.scanner.ScanScene())
        {
            // The game already creates both copies of a location's baked loot.
            // Wait for the location bindings instead of spawning a duplicate mirror.
            if ((component is Inventory || component is Character) && runtime.IsLocationObject(component)) continue;
            if (component is Inventory inventory && inventory.invType == Inventory.InvType.deathDrop)
            {
                // Disabled drop slots under a newly spawned NPC are not independent
                // prefabs. They become eligible when the game actually exposes them.
                if (!inventory.gameObject.activeInHierarchy || runtime.replication.TryGetId(inventory, out _)) continue;
                seen.Add(inventory);
                if (hostInventories.ContainsKey(inventory)) continue;
                byte[] initialState;
                try { initialState = ReplicationProtocolCodec.Encode(runtime.replication.CaptureInventoryState(inventory, 0)); }
                catch (Exception error) { runtime.log?.LogWarning($"Initial container capture failed ({inventory.name}): {error.Message}"); initialState = Array.Empty<byte>(); }
                var message = BuildSpawn(RuntimeEntityKind.LootContainer, inventory.name, inventory.transform.position, inventory.transform.rotation, initialState, inventory);
                if (message.RuntimeEntityId == 0) continue;
                hostInventories[inventory] = message.RuntimeEntityId;
                runtime.replication.RegisterBinding(new WorldEntityBinding{Id=new EntityId(message.RuntimeEntityId,false),Root=inventory.gameObject,Primary=inventory,Inventory=inventory,Item=inventory.GetComponentInChildren<Item>(),Kind=WorldEntityKind.LootContainer});
                // Broadcast immediately so the event cannot be missed while waiting for a range update.
                foreach (var rp in runtime.readyPeers.ToArray()) SendSpawnTo(rp, message);
                runtime.log?.LogInfo($"Host spawned event container id={message.RuntimeEntityId} prefab={inventory.name} position=({message.X:F0},{message.Y:F0},{message.Z:F0}).");
            }
            else if (component is Inventory dropped && dropped.invType == Inventory.InvType.itemInv
                && !runtime.replication.TryGetId(dropped, out _))
            {
                seenDropped.Add(dropped);
                if (hostInventories.ContainsKey(dropped)) continue;
                byte[] droppedInitialState;
                try { droppedInitialState = ReplicationProtocolCodec.Encode(runtime.replication.CaptureInventoryState(dropped, 0)); }
                catch (Exception error) { runtime.log?.LogWarning($"Initial drop capture failed ({dropped.name}): {error.Message}"); droppedInitialState = Array.Empty<byte>(); }
                var droppedMessage = BuildSpawn(RuntimeEntityKind.DroppedItem, dropped.name, dropped.transform.position, dropped.transform.rotation, droppedInitialState);
                if (droppedMessage.RuntimeEntityId == 0) continue;
                hostInventories[dropped] = droppedMessage.RuntimeEntityId;
                runtime.replication.RegisterBinding(new WorldEntityBinding{Id=new EntityId(droppedMessage.RuntimeEntityId,false),Root=dropped.gameObject,Primary=dropped,Inventory=dropped,Item=dropped.GetComponentInChildren<Item>(),Kind=WorldEntityKind.DroppedItem});
                // Make host drops visible to guests immediately.
                foreach (var rp in runtime.readyPeers.ToArray()) SendSpawnTo(rp, droppedMessage);
                runtime.log?.LogInfo($"Host spawned drop id={droppedMessage.RuntimeEntityId} position=({droppedMessage.X:F0},{droppedMessage.Y:F0},{droppedMessage.Z:F0}).");
            }
            else if (component is Character character)
            {
                if (runtime.replication.TryGetId(character, out var known) && known.IsPersistent) continue; // Track runtime objects in the current enemy scan.
                seenEnemies.Add(character); // A corpse is still present.
                if (!character.alive) continue;
                if (hostEnemies.ContainsKey(character)) continue;
                var prefabName = character.name.Replace("(Clone)", "");
                var enemyMessage = BuildSpawn(RuntimeEntityKind.Enemy, prefabName, character.transform.position, character.transform.rotation);
                if (enemyMessage.RuntimeEntityId == 0) continue;
                hostEnemies[character] = enemyMessage.RuntimeEntityId;
                runtime.replication.RegisterBinding(new WorldEntityBinding{Id=new EntityId(enemyMessage.RuntimeEntityId,false),Root=character.gameObject,Primary=character,Character=character,Item=character.GetComponentInChildren<Item>(),Kind=WorldEntityKind.Enemy});
                // Announce runtime enemies immediately.
                foreach (var rp in runtime.readyPeers.ToArray()) SendSpawnTo(rp, enemyMessage);
                runtime.log?.LogInfo($"Host spawned enemy id={enemyMessage.RuntimeEntityId} prefab={prefabName} position=({enemyMessage.X:F0},{enemyMessage.Y:F0},{enemyMessage.Z:F0}).");
            }
        }
        scanStopwatch.Stop();
        if (scanStopwatch.ElapsedMilliseconds > 150) runtime.log?.LogWarning($"Runtime entity scan took {scanStopwatch.ElapsedMilliseconds} ms.");
        // Detect destroyed persistent entities first, then send despawn notifications.
        var despawnWires = new List<EntityStateWire>();
        foreach (var id in runtime.replication.EntitySnapshot().Where(pair => pair.Key.IsPersistent && pair.Value == null).Select(pair => pair.Key).ToArray())
            despawnWires.Add(runtime.replication.ForceDespawn(id));
        if (despawnWires.Count > 0)
        {
            var deltaPayload = ReplicationProtocolCodec.Encode(new EntityDeltaMessage(runtime.CurrentScene, runtime.serverTick, Array.Empty<EntityStateWire>(), despawnWires.ToArray()));
            runtime.JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.EntityDelta, deltaPayload);
            foreach (var readyPeer in runtime.readyPeers.ToArray()) runtime.Queue(readyPeer, ProtocolMessageType.EntityDelta, deltaPayload);
            runtime.log?.LogInfo($"Host removed {despawnWires.Count} destroyed persistent entities.");
        }
        // For registered drops, trust Unity destruction rather than absence from a scan.
        foreach (var pair in hostInventories.ToArray())
        {
            var inv = pair.Key;
            bool dead = false;
            if (inv == null) dead = true;
#if TOGETHER
            // Culling a distant actor does not consume its inventory.
            else if (inv.invType == Inventory.InvType.deathDrop && inv.GetComponent<Character>() != null) continue;
#endif
            else try { dead = inv.gameObject == null || !inv.gameObject.activeInHierarchy; } catch (Exception) { dead = true; }
            if (dead)
            {
                hostInventories.Remove(pair.Key);
                pendingEvents.Remove(pair.Value);
                // Send before clearing the record of who received the spawn.
                BroadcastDespawn(pair.Value, RuntimeEntityDespawnReason.Collected);
                dispatch.ClearEvent(pair.Value);
                runtime.replication.UnregisterRuntimeEntity(new EntityId(pair.Value, false));
                runtime.log?.LogInfo($"[RUNTIME-CHECK] id={pair.Value} host drop destroyed. Sent despawn and released binding.");
            }
        }
        foreach (var pair in hostEnemies.ToArray())
        {
            if (pair.Key == null || !seenEnemies.Contains(pair.Key))
            {
                hostEnemies.Remove(pair.Key);
                pendingEvents.Remove(pair.Value);
                BroadcastDespawn(pair.Value, RuntimeEntityDespawnReason.Died);
                runtime.replication.UnregisterRuntimeEntity(new EntityId(pair.Value, false));
            }
        }
        foreach (var pair in pendingEvents.ToArray())
        {
            var message = pair.Value;
            foreach (var readyPeer in runtime.readyPeers.ToArray())
            {
                if (!runtime.Players.TryGetRemotePosition(readyPeer, out var pose))
                {
                    // Throttle reports of missing client positions that prevent spawn delivery.
                    if (Time.unscaledTime - lastPoseWarnAt > 10f)
                    {
                        lastPoseWarnAt = Time.unscaledTime;
                        runtime.log?.LogWarning($"No pose for player {readyPeer}. Deferring spawn id={message.RuntimeEntityId} kind={message.Kind}.");
                    }
                    continue;
                }
                var dx = pose.x - message.X; var dz = pose.z - message.Z;
                if (dx * dx + dz * dz > TriggerRange * TriggerRange) continue;
                if (!dispatch.TryMark(message.RuntimeEntityId, readyPeer)) continue;
                SendSpawnTo(readyPeer, message);
                runtime.log?.LogInfo($"Sent to peer {readyPeer}: id={message.RuntimeEntityId} kind={message.Kind} prefab={message.PrototypeId} distance={(float)Math.Sqrt(dx*dx+dz*dz):F1} m.");
            }
        }
    }

    public int PendingCount => pendingEvents.Count;

    /// <summary>Clear scene state while keeping entity IDs monotonic.</summary>
    public void OnSceneChanged()
    {
        pendingEvents.Clear();
        spawnOrigins.Clear();
        clientInventoryMirrors.Clear();
        clientEnemyMirrors.Clear();
        hostInventories.Clear();
        hostEnemies.Clear();
        dispatch.Clear();
        registry.ClearAlive();
    }

    /// <summary>Reset all state on disconnect.</summary>
    public void Reset() => OnSceneChanged();

    // Client operations.

    internal void QueueDropFallback(int peer, ulong id)
    {
        if (spawnOrigins.TryGetValue(id, out var spawn)) SendSpawnTo(peer, spawn);
    }

    internal bool AdoptLocalDrop(EntityId id, Inventory inventory)
    {
        if (id.IsPersistent || id.Value == 0 || inventory == null || registry.TryGet(id.Value, out _)) return false;
        if (!registry.Register(new RuntimeEntityRecord(id.Value, RuntimeEntityKind.DroppedItem, "Items/DroppedItem",
            runtime.CurrentScene, runtime.serverTick, RuntimeEntityLifecycleState.Spawned, inventory))) return false;
        clientInventoryMirrors[id.Value] = inventory.transform;
        runtime.replication.RegisterBinding(new WorldEntityBinding
        {
            Id = id, Root = inventory.gameObject, Primary = inventory, Inventory = inventory,
            Item = inventory.GetComponentInChildren<Item>(true), Kind = WorldEntityKind.DroppedItem
        });
        return true;
    }

    internal void ReleasePeer(int peer) => dispatch.ClearPeer(peer);

    internal RuntimeEntitySpawnMessage[] CaptureSnapshotSpawns(EntityStateWire[] states)
    {
        var spawns = new List<RuntimeEntitySpawnMessage>();
        foreach (var state in states.Where(s => !s.Persistent).OrderBy(s => s.Value))
        {
            if (!registry.TryGet(state.Value, out var record) || !spawnOrigins.TryGetValue(state.Value, out var original)
                || record.Scene != runtime.CurrentScene || !runtime.replication.TryGetComponent(new EntityId(state.Value, false), out var target)
                || target == null) throw new InvalidOperationException("Missing live runtime origin");
            var initial = original.InitialState;
            if (target is Inventory inventory)
                initial = ReplicationProtocolCodec.Encode(runtime.replication.CaptureInventoryState(inventory, state.Value));
            var spawn = new RuntimeEntitySpawnMessage(state.Value, record.Kind, original.PrototypeId, record.Scene,
                state.X, state.Y, state.Z, state.Qx, state.Qy, state.Qz, state.Qw, initial, original.ServerTick);
#if TOGETHER
            if (target is Inventory loot && record.Kind == RuntimeEntityKind.LootContainer)
                spawn = WithLootOwner(spawn, loot);
#endif
            spawns.Add(spawn);
        }
        return spawns.ToArray();
    }

    internal void MarkSnapshotRecipients(int peer, RuntimeEntitySpawnMessage[] spawns)
    {
        foreach (var spawn in spawns) dispatch.TryMark(spawn.RuntimeEntityId, peer);
    }

    internal bool TryApplySnapshotSpawn(RuntimeEntitySpawnMessage spawn)
    {
        if (registry.TryGet(spawn.RuntimeEntityId, out _) || spawn.Scene != runtime.CurrentScene) return false;
        // A serialized copy can already exist outside the persistent manifest. Only reuse a
        // unique matching prototype at the exact saved position. Never select a nearest candidate.
        var position = new Vector3(spawn.X, spawn.Y, spawn.Z);
#if TOGETHER
        if (spawn.LootOwner != 0)
        {
            HandleSpawn(spawn, true);
            return runtime.replication.TryGetComponent(new EntityId(spawn.RuntimeEntityId, false), out var loot) && loot is Inventory;
        }
        var source = snapshotCandidates ?? runtime.scanner.ScanScene();
#else
        var source = runtime.scanner.ScanScene();
#endif
        var prototype = System.IO.Path.GetFileName(spawn.PrototypeId).Replace("(Clone)", "");
        var candidates = source.Where(c => c != null &&
            (c.transform.position - position).sqrMagnitude <= 0.0001f &&
            c.name.Replace("(Clone)", "") == prototype && !runtime.replication.TryGetId(c, out _) &&
            ((spawn.Kind == RuntimeEntityKind.Enemy && c is Character) ||
             (spawn.Kind == RuntimeEntityKind.LootContainer && c is Inventory inv && inv.invType == Inventory.InvType.deathDrop) ||
             (spawn.Kind == RuntimeEntityKind.DroppedItem && c is Inventory drop && drop.invType == Inventory.InvType.itemInv)))
            .Take(2).ToArray();
        if (candidates.Length == 0)
        {
            HandleSpawn(spawn, true);
            return runtime.replication.TryGetComponent(new EntityId(spawn.RuntimeEntityId, false), out var mirror) && mirror != null;
        }
        if (candidates.Length != 1) return false;
        var target = candidates[0];
        if (target is Inventory container)
        {
            if (spawn.InitialState.Length == 0) return false;
            var expected = ReplicationProtocolCodec.DecodeInventoryState(spawn.InitialState);
            var local = runtime.replication.CaptureInventoryState(container, spawn.RuntimeEntityId);
            if (!DarkwoodEntityStateAdapter.SlotsEqual(expected.Slots, local.Slots)) return false;
            clientInventoryMirrors.Add(spawn.RuntimeEntityId, container.transform);
        }
        if (target is Character character)
        {
            World.CharacterProxyStateStore.Enter(character);
            clientEnemyMirrors.Add(spawn.RuntimeEntityId, character);
        }
        runtime.replication.RegisterRuntimeEntity(new EntityId(spawn.RuntimeEntityId, false), target);
        return registry.Register(new RuntimeEntityRecord(spawn.RuntimeEntityId, spawn.Kind, spawn.PrototypeId,
            spawn.Scene, spawn.ServerTick, RuntimeEntityLifecycleState.Spawned, target));
    }

    internal bool TryApplyCatchUpSpawn(RuntimeEntitySpawnMessage spawn)
    {
        if (registry.TryGet(spawn.RuntimeEntityId, out _)) return false;
        HandleSpawn(spawn);
        return runtime.replication.TryGetBinding(new EntityId(spawn.RuntimeEntityId, false), out var binding)
            && binding.Primary != null;
    }

    /// <summary>Register a spawn and create the corresponding local proxy.</summary>
    public void HandleSpawn(RuntimeEntitySpawnMessage spawn, bool snapshot = false)
    {
        if (spawn.Scene != runtime.CurrentScene || !registry.Register(new RuntimeEntityRecord(spawn.RuntimeEntityId, spawn.Kind,
            spawn.PrototypeId, spawn.Scene, spawn.ServerTick, RuntimeEntityLifecycleState.Spawned))) return;
        runtime.log?.LogInfo($"Guest registered runtime entity id={spawn.RuntimeEntityId} kind={spawn.Kind} prototype={spawn.PrototypeId}.");
        if (spawn.Kind == RuntimeEntityKind.LootContainer) SpawnLootContainerMirror(spawn);
        else if (spawn.Kind == RuntimeEntityKind.DroppedItem) SpawnDroppedItemMirror(spawn, snapshot);
        else if (spawn.Kind == RuntimeEntityKind.Enemy) SpawnEnemyMirror(spawn);
    }

    /// <summary>Remove the registration, proxy and replication binding on despawn.</summary>
    public void HandleDespawn(RuntimeEntityDespawnMessage despawn)
    {
        if (!registry.Remove(despawn.RuntimeEntityId)) return;
        if (clientInventoryMirrors.TryGetValue(despawn.RuntimeEntityId, out var mirror))
        {
            clientInventoryMirrors.Remove(despawn.RuntimeEntityId);
            runtime.replication.UnregisterRuntimeEntity(new EntityId(despawn.RuntimeEntityId, false));
            if (mirror != null && !clientEnemyMirrors.Values.Any(c => c != null && c.transform == mirror))
                UnityEngine.Object.Destroy(mirror.gameObject);
        }
        if (clientEnemyMirrors.TryGetValue(despawn.RuntimeEntityId, out var enemy))
        {
            clientEnemyMirrors.Remove(despawn.RuntimeEntityId);
            runtime.replication.UnregisterRuntimeEntity(new EntityId(despawn.RuntimeEntityId, false));
            if (enemy != null && !clientInventoryMirrors.Values.Contains(enemy.transform))
                UnityEngine.Object.Destroy(enemy.gameObject);
        }
        runtime.log?.LogInfo($"[RUNTIME] Received despawn id={despawn.RuntimeEntityId} reason={despawn.Reason}. Removed proxy and replication binding.");
        // Ensure destroying the world proxy cannot destroy the item on the cursor.
        try
        {
            var c = Singleton<Controller>.Instance;
            if (c != null && !InvItemClass.isNull(c.pickedUpItem))
            {
                var it = c.pickedUpItem;
                bool slotAlive = false; string slotInv = "none";
                try { if (it.slot != null && it.slot.inventory != null) { slotAlive = it.slot.inventory.gameObject != null && it.slot.inventory.gameObject.activeInHierarchy; slotInv = it.slot.inventory.invType.ToString(); } } catch (Exception) { slotAlive = false; }
                bool uiAlive = false; string spr = "none";
                try { if (it.UIInvItem != null) { uiAlive = it.UIInvItem.gameObject != null && it.UIInvItem.gameObject.activeInHierarchy; if (it.UIInvItem.sprite != null) spr = it.UIInvItem.sprite.spriteId.ToString(); } } catch (Exception) { }
                runtime.log?.LogInfo($"[CURSOR-WORLD-AFTER-DESPAWN] type={it.type} amount={it.amount} pickedUpItem=yes slotInventoryAlive={slotAlive} slotInventoryType={slotInv} uiAlive={uiAlive} spriteId={spr}");
            }
        }
        catch (Exception) { }
    }

    /// <summary>Check whether the component belongs to a known runtime drop.</summary>
    public bool IsKnownDroppedMirror(Component c)
    {
        if (c == null) return false;
        foreach (var kv in clientInventoryMirrors)
            if (kv.Value != null && kv.Value == c.transform) return true;
        return false;
    }

    // A live character and its death-drop inventory have separate network IDs,
    // but share one prefab. Both announcements may arrive during the same scan.
    private GameObject? CreateRuntimeMirror(RuntimeEntitySpawnMessage spawn)
    {
        var position = new Vector3(spawn.X, spawn.Y, spawn.Z);
        var key = spawn.PrototypeId.Replace("(Clone)", "");
        bool enemy = spawn.Kind == RuntimeEntityKind.Enemy;
        var others = enemy
            ? clientInventoryMirrors.Values.AsEnumerable()
            : clientEnemyMirrors.Values.Where(c => c != null).Select(c => c.transform);
        var matches = others.Where(t => t != null && t.name == key &&
            (t.position - position).sqrMagnitude <= 0.0001f && t.GetComponent<Character>() != null &&
            t.GetComponent<Inventory>() != null &&
            (enemy ? !clientEnemyMirrors.Values.Contains(t.GetComponent<Character>()) :
                !clientInventoryMirrors.Values.Contains(t))).Take(2).ToArray();
        if (matches.Length == 1) return matches[0].gameObject;
        if (!enemy && (key == "DeathInventory" || key == "DeathInventoryChapter2"))
        {
            // NPC inventories are children of the character. They have no
            // standalone prefab and their local elevation may still be settling.
            var children = clientEnemyMirrors.Values.Where(c => c != null)
                .SelectMany(c => c.GetComponentsInChildren<Inventory>(true))
                .Where(i => i.name == key && i.invType == Inventory.InvType.deathDrop &&
                    SameHorizontalPosition(i.transform.position, position) &&
                    !runtime.replication.TryGetId(i, out _)).Take(2).ToArray();
            if (children.Length == 1) return children[0].gameObject;
        }
        // The morning trader belongs to a hideout, not the generic character
        // folder. Reuse the game's reference when both sides reach morning.
#if TOGETHER
        if (enemy && key == "Wolfman_att")
        {
            var wolf = WolfAtHideout(position);
            if (wolf != null) return wolf;
        }
#endif
        bool trader = enemy && (key == "NightTrader" || key == "TheThree");
        if (trader)
        {
            var chapter = key == "NightTrader" ? 1 : 2;
            var locations = UnityEngine.Object.FindObjectsOfType<Location>()
                .Where(x => x.chapterId == chapter && x.traderPosition != null &&
                    SameHorizontalPosition(x.traderPosition.transform.position, position)).Take(2).ToArray();
            if (locations.Length == 1)
            {
                // NPC.name is the dialogue key and hides Unity's object name.
                // Once the hideout owns a trader, never create a second copy.
                var npc = locations[0].spawnTrader();
                if (npc != null) return npc.gameObject;
                if (locations[0].trader != null) return null;
            }
        }
        // Vanilla spawns characters from Prefabs/Characters, whereas the host
        // scanner reports just the instantiated name.
        var prefab = Resources.Load<GameObject>("Prefabs/" + key);
        if (prefab == null && key.IndexOf('/') < 0)
            prefab = Resources.Load<GameObject>("Prefabs/Characters/" + key);
        if (prefab == null && enemy && key.IndexOf('/') < 0 && key.IndexOf('\\') < 0)
            prefab = Resources.Load<GameObject>("Prefabs/Characters/NPC/" + key);
        if (prefab == null || (enemy && prefab.GetComponent<Character>() == null) ||
            (!enemy && prefab.GetComponent<Inventory>() == null)) return null;
        var go = global::Core.AddPrefab(prefab, position, new Quaternion(spawn.Qx, spawn.Qy, spawn.Qz, spawn.Qw),
            global::Core.ItemContainer, worldSpace: true);
        if (!enemy && go != null && go.GetComponent<Character>() is Character character)
            World.CharacterProxyStateStore.Enter(character);
        return go;
    }

    // The game moves the NPC to the floor after spawning. Its marker keeps
    // the original elevation, so compare only the horizontal coordinates.
    private static bool SameHorizontalPosition(Vector3 marker, Vector3 position) =>
        Mathf.Abs(marker.x - position.x) < 0.1f && Mathf.Abs(marker.z - position.z) < 0.1f;

    private void SpawnLootContainerMirror(RuntimeEntitySpawnMessage spawn)
    {
        try
        {
#if TOGETHER
            Inventory? ownerInventory = spawn.LootOwner != 0 ? OwnedInventory(spawn) : null;
#else
            Inventory? ownerInventory = null;
#endif
            var go = ownerInventory != null ? ownerInventory.gameObject : CreateRuntimeMirror(spawn);
            if (go == null) { runtime.log?.LogWarning($"Runtime container prefab unavailable: {spawn.PrototypeId}."); return; }
            var inventory = ownerInventory ?? go.GetComponent<Inventory>();
            if (inventory == null) { UnityEngine.Object.Destroy(go); return; }
            if (spawn.InitialState.Length > 0)
            {
                var state = ReplicationProtocolCodec.DecodeInventoryState(spawn.InitialState);
                var slots = new DarkwoodInventorySlot[state.Slots.Length];
                for (var i = 0; i < slots.Length; i++) { var s = state.Slots[i]; slots[i] = new DarkwoodInventorySlot { Type = s.Type, Amount = s.Amount, Durability = s.Durability, Quality = s.Quality, Recipe = s.Recipe, Equipment = s.Equipment }; }
                DarkwoodInventoryAdapter.Apply(inventory, slots);
            }
            if (go.GetComponentInParent<Character>() == null)
                foreach (var col in go.GetComponentsInChildren<Collider>(true)) col.enabled = false;
            runtime.replication.RegisterBinding(new WorldEntityBinding{Id=new EntityId(spawn.RuntimeEntityId,false),Root=go,Primary=inventory,Inventory=inventory,Item=go.GetComponentInChildren<Item>(),Kind=WorldEntityKind.LootContainer});
            clientInventoryMirrors[spawn.RuntimeEntityId] = go.transform;
            runtime.log?.LogInfo($"Guest created container proxy id={spawn.RuntimeEntityId} prefab={spawn.PrototypeId} slots={(inventory != null ? inventory.slots.Count : 0)}.");
        }
        catch (Exception error) { runtime.log?.LogWarning($"Runtime container creation failed ({spawn.PrototypeId}): {error.Message}"); }
    }

    private void SpawnDroppedItemMirror(RuntimeEntitySpawnMessage spawn, bool snapshot)
    {
        try
        {
            // The originating client has already created the dropped item locally.
            var pending = snapshot ? null : runtime.TakePendingLocalDrop(spawn);
            Inventory dropped = null!;
            GameObject go = null!;
            if (pending != null)
            {
                dropped = pending;
                go = dropped.gameObject;
                runtime.log?.LogInfo($"[TRUST] Reused original local drop as proxy id={spawn.RuntimeEntityId}.");
            }
            else
            {
                // Look for a nearby native drop of the same type before creating another.
                var authoritativeType = "";
                if (spawn.InitialState.Length > 0)
                {
                    try
                    {
                        var st = ReplicationProtocolCodec.DecodeInventoryState(spawn.InitialState);
                        if (st.Slots.Length > 0) authoritativeType = st.Slots[0].Type ?? "";
                    }
                    catch (Exception) { }
                }
                var adopted = false;
                if (!snapshot && !string.IsNullOrEmpty(authoritativeType))
                {
                    try
                    {
                        foreach (var existing in UnityEngine.Object.FindObjectsOfType<Inventory>())
                        {
                            if (existing == null || existing.gameObject == null) continue;
                            if (existing.invType != Inventory.InvType.itemInv && existing.invType != Inventory.InvType.deathDrop) continue;
                            if (existing.slots == null || existing.slots.Count == 0 || InvItemClass.isNull(existing.slots[0].invItem)) continue;
                            if (existing.slots[0].invItem.type != authoritativeType) continue;
                            if (Vector3.Distance(existing.transform.position, new Vector3(spawn.X, spawn.Y, spawn.Z)) > 6f) continue;
                            if (runtime.replication.TryGetId(existing, out _)) continue;
                            // Reserve unconfirmed local drops for the matching owner acknowledgement.
                            if (runtime.IsLocalDropPending(existing)) continue;
                            if (adopted) throw new InvalidOperationException("Ambiguous drop mirror candidates");
                            dropped = existing; go = existing.gameObject; adopted = true;
                        }
                    }
                    catch (InvalidOperationException) { throw; }
                }
                if (adopted)
                {
                    runtime.log?.LogInfo($"[DROP-MIRROR] Adopted matching local drop id={spawn.RuntimeEntityId} type={authoritativeType}.");
                }
                else
                {
                    // Prefer the item's own world prefab when it represents a drop.
                    go = null;
                    var protoPrefab = (UnityEngine.Object)null;
                    try
                    {
                        if (!string.IsNullOrEmpty(authoritativeType) && Singleton<ItemsDatabase>.Instance != null)
                        {
                            var entry = Singleton<ItemsDatabase>.Instance.getItem(authoritativeType, false);
                            if (entry != null && entry.item != null) protoPrefab = entry.item;
                        }
                    }
                    catch (Exception) { }
                    var usedProto = false;
                    if (protoPrefab != null)
                    {
                        try
                        {
                            go = global::Core.AddPrefab((GameObject)protoPrefab, new Vector3(spawn.X, spawn.Y, spawn.Z), new Quaternion(spawn.Qx, spawn.Qy, spawn.Qz, spawn.Qw), global::Core.ItemContainer);
                            if (go != null)
                            {
                                var inv0 = go.GetComponent<Inventory>();
                                var thrown0 = go.GetComponentInChildren<ThrownItem>(true);
                                if (inv0 == null || thrown0 != null)
                                {
                                    // Use the generic drop for projectiles and other unsuitable prefabs.
                                    runtime.log?.LogInfo($"[DROP-MIRROR] runtimeId={spawn.RuntimeEntityId} prefab {authoritativeType}.item is not a world drop (inventory={(inv0 != null ? "yes" : "none")} thrown={(thrown0 != null ? "yes" : "none")} name={go.name}). Using the generic drop.");
                                    UnityEngine.Object.Destroy(go);
                                    go = null;
                                }
                                else usedProto = true;
                            }
                        }
                        catch (Exception) { go = null; }
                    }
                    if (!usedProto)
                    {
                        try
                        {
                            go = global::Core.AddPrefab("Items/DroppedItem", new Vector3(spawn.X, spawn.Y, spawn.Z), new Quaternion(spawn.Qx, spawn.Qy, spawn.Qz, spawn.Qw), global::Core.ItemContainer);
                        }
                        catch (Exception) { go = null; }
                    }
                    if (go == null) { runtime.log?.LogWarning($"Drop proxy prefab {spawn.PrototypeId} is missing or unavailable."); return; }
                    dropped = go.GetComponent<Inventory>();
                    if (dropped == null)
                    {
                        // Report the component hierarchy if the inventory cannot be found.
                        try
                        {
                            var sb = new System.Text.StringBuilder();
                            foreach (var c in go.GetComponentsInChildren<Component>(true)) { if (sb.Length > 1200) break; sb.Append(c.GetType().Name).Append(','); }
                            var invChild = go.GetComponentInChildren<Inventory>(true);
                            runtime.log?.LogWarning($"No inventory at the drop root: {spawn.PrototypeId} name={go.name} active={go.activeSelf} parent={(go.transform.parent != null ? go.transform.parent.name : "null")} childInv={(invChild != null ? "present:" + invChild.name : "none")} comps=[{sb}]");
                        }
                        catch (Exception) { }
                        UnityEngine.Object.Destroy(go);
                        runtime.log?.LogWarning($"Drop proxy has no Inventory: {spawn.PrototypeId}.");
                        return;
                    }
                    if (spawn.InitialState.Length > 0)
                    {
                        var state = ReplicationProtocolCodec.DecodeInventoryState(spawn.InitialState);
                        if (state.Slots.Length > 0)
                        {
                            var s = state.Slots[0];
                            // Use the generic dropped-item prefab for items without a world model.
                            try { if (dropped.slots == null) { UnityEngine.Object.Destroy(go); runtime.log?.LogWarning($"Drop proxy has null slots: {spawn.PrototypeId}."); return; } } catch (Exception) { }
                            try
                            {
                                while (dropped.slots.Count < state.Slots.Length) dropped.addSlot();
                            }
                            catch (Exception error) { runtime.log?.LogWarning($"Failed to add a proxy slot ({spawn.PrototypeId}): {error.Message}"); }
                            if (dropped.slots.Count > 0)
                            {
                                var slot = dropped.slots[0];
                                slot.inventory = dropped;
                                // Create the item by type so the game initializes its native properties.
                                if (!InvItemClass.isNull(slot.invItem)) slot.invItem.clear();
                                slot.createItem(DarkwoodInventoryAdapter.Restore(s.Type, s.Durability, s.Amount, (InvItem.ModifierQuality)s.Quality, s.Recipe, s.Equipment));
                                try { dropped.refreshItems(); } catch (Exception) { }
                                runtime.log?.LogInfo($"[DROP-MIRROR] runtimeId={spawn.RuntimeEntityId} authoritativeType={s.Type} amount={s.Amount} prefab={(usedProto ? "prototype:" + s.Type : "generic")} slots={dropped.slots.Count}");
                            }
                        }
                    }
                    else if (dropped.slots == null || dropped.slots.Count == 0)
                    {
                        // Discard empty proxies with no initial contents or slots.
                        UnityEngine.Object.Destroy(go);
                        runtime.log?.LogWarning($"Drop proxy has no contents or initial state: {spawn.PrototypeId}.");
                        return;
                    }
                }
            }
            // Keep the collider for pickup requests.
            var item = go.GetComponentInChildren<Item>();
            if (item != null) item.isDroppedItem = true;
            // Watch placed traps for local triggers and notify the host.
            try { if (item != null && DarkwoodMultiplayerFramework.DarkwoodAdapter.World.BearTrapStateAdapter.IsBearTrap(item)) runtime.WatchTrap(item); } catch (Exception) { }
            runtime.replication.RegisterBinding(new WorldEntityBinding{Id=new EntityId(spawn.RuntimeEntityId,false),Root=go,Primary=dropped,Inventory=dropped,Item=item,Kind=WorldEntityKind.DroppedItem});
            clientInventoryMirrors[spawn.RuntimeEntityId] = go.transform;
            runtime.log?.LogInfo($"Guest created interactive drop proxy id={spawn.RuntimeEntityId} type={spawn.PrototypeId}.");
        }
        catch (Exception error) { runtime.log?.LogWarning($"Drop proxy creation failed ({spawn.PrototypeId}): {error.Message}"); }
    }

    private void SpawnEnemyMirror(RuntimeEntitySpawnMessage spawn)
    {
        try
        {
            var go = CreateRuntimeMirror(spawn);
            if (go == null) { runtime.log?.LogWarning($"Enemy prefab {spawn.PrototypeId} is missing or unavailable."); return; }
            var character = go.GetComponent<Character>();
            if (character == null) { UnityEngine.Object.Destroy(go); runtime.log?.LogWarning($"Spawned enemy has no Character component: {spawn.PrototypeId}."); return; }
            World.CharacterProxyStateStore.Enter(character);
            runtime.replication.RegisterRuntimeEntity(new EntityId(spawn.RuntimeEntityId, false), character);
            clientEnemyMirrors[spawn.RuntimeEntityId] = character;
            runtime.log?.LogInfo($"Guest created enemy proxy id={spawn.RuntimeEntityId} prefab={spawn.PrototypeId} health={character.health:F0}/{character.maxHealth:F0}.");
        }
        catch (Exception error) { runtime.log?.LogWarning($"Enemy creation failed ({spawn.PrototypeId}): {error.Message}"); }
    }

    // Check that the runtime entity still exists before accepting a pickup.
    public bool TryGetRuntimeEntity(EntityId id, out Component component) => runtime.replication.TryGetComponent(id, out component!);
    // Create the authoritative world drop on the host when committing a drop.
    public EntityId CreateAndRegisterFromDropCommit(DropCommitMessage msg, int sourcePeer)
    {
        if (!runtime.Session.IsHost) return default;
        var pos = new Vector3(msg.X, msg.Y, msg.Z);
        var rot = new Quaternion(msg.Qx, msg.Qy, msg.Qz, msg.Qw);
        var dropped = runtime.World?.CreateDroppedItemFromState(msg.ItemType, msg.Amount, msg.Durability, msg.Quality, msg.Recipe, pos, rot, msg.Equipment);
        if (dropped == null)
        {
            runtime.log?.LogWarning($"[DROP-COMMIT] Host failed to create drop {msg.ItemType} x{msg.Amount}");
            return default;
        }
        // Capture the resulting native state rather than trusting the submitted fields.
        var initialBytes = ReplicationProtocolCodec.Encode(DarkwoodEntityStateAdapter.CaptureInventory(default, dropped, runtime.replication.AllocateRevision()));
        var rid = RegisterAndBroadcastDroppedItem(dropped, pos, rot, initialBytes, sourcePeer);
        if (rid == 0)
        {
            runtime.log?.LogWarning($"[DROP-COMMIT] Host failed to register runtime entity: {msg.ItemType}");
            return default;
        }
        return new EntityId(rid, false);
    }
}
