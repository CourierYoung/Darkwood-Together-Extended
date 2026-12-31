// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

// A creature's inventory can be announced minutes after the creature. The
// creature may move, die, or get culled while the guest is joining. Bind by
// owner ID before populating the inventory with the host's original contents.
public sealed partial class DarkwoodRuntimeEntityService
{
    private IEnumerable<Component>? snapshotCandidates;

    // Morning visitors can already exist in the save. Their marker stays
    // on the floor while the character's vertical position is still settling.
    private static GameObject? WolfAtHideout(Vector3 position)
    {
        var homes = UnityEngine.Object.FindObjectsOfType<Location>(true)
            .Where(x => x.wolfPosition != null &&
                SameHorizontalPosition(x.wolfPosition.transform.position, position)).Take(2).ToArray();
        if (homes.Length != 1) return null;
        var home = homes[0];
        if (home.wolf == null && home.characters != null) home.spawnWolf();
        // The first call of spawnWolf creates home.wolf and returns null.
        return home.wolf;
    }


    private RuntimeEntitySpawnMessage WithLootOwner(RuntimeEntitySpawnMessage spawn, Inventory inventory)
    {
        var actor = inventory.GetComponentInParent<Character>();
        if (actor == null || !runtime.replication.TryGetId(actor, out var id)) return spawn;
        if (inventory.gameObject == actor.gameObject)
        {
            if (actor.inventory != inventory) return spawn;
        }
        else if (!IsDeathSlot(inventory.name) || inventory.invType != Inventory.InvType.deathDrop) return spawn;
        return new RuntimeEntitySpawnMessage(spawn, id.Value, id.IsPersistent);
    }

    private static bool IsDeathSlot(string name) => name == "DeathInventory" || name == "DeathInventoryChapter2";

    private Inventory OwnedInventory(RuntimeEntitySpawnMessage spawn)
    {
        var id = new EntityId(spawn.LootOwner, spawn.LootOwnerPersistent);
        if (!runtime.replication.TryGetComponent(id, out var component) ||
            component is not Character actor || actor == null)
            throw new InvalidDataException($"Loot owner {id} is unavailable.");
        if (IsDeathSlot(spawn.PrototypeId))
        {
            var matches = actor.GetComponentsInChildren<Inventory>(true)
                .Where(i => i.name == spawn.PrototypeId && i.invType == Inventory.InvType.deathDrop &&
                    i.GetComponentInParent<Character>() == actor && !runtime.replication.TryGetId(i, out _))
                .Take(2).ToArray();
            if (matches.Length != 1) throw new InvalidDataException($"Missing or duplicate {spawn.PrototypeId} on {id}.");
            return matches[0];
        }
        var inventory = actor.inventory;
        if (inventory == null) inventory = actor.GetComponent<Inventory>();
        if (inventory == null || inventory.gameObject != actor.gameObject ||
            runtime.replication.TryGetId(inventory, out _))
            throw new InvalidDataException($"Missing or duplicate loot for {id}.");
        return inventory;
    }

    internal void ApplyRuntimeSnapshot(RuntimeEntitySpawnMessage[] spawns)
    {
        if (spawns.Length == 0) return;
        // Snapshot the serialized candidates once. Mirrors created in this loop
        // are never candidates for another entity with a similar name.
        snapshotCandidates = runtime.scanner.ScanScene()
            .Where(c => c is Character || c is Inventory).ToArray();
        try
        {
            foreach (var spawn in spawns.OrderBy(s => s.LootOwner != 0))
                if (!TryApplySnapshotSpawn(spawn))
                    throw new InvalidDataException($"Failed to bind {spawn.Kind} {spawn.RuntimeEntityId} ({spawn.PrototypeId}, owner {spawn.LootOwner}).");
        }
        finally { snapshotCandidates = null; }
    }
}
