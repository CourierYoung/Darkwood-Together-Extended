// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;

namespace DarkwoodTogether;

internal static partial class Fix
{
    // Keep the host's native bag in the world save. A guest's native bag lives
    // in that guest's private records, including after a host restart.
    private static readonly Dictionary<Inventory, ulong> recoveries = new();

    private sealed class RecoveryBag
    {
        internal string Scene;
        internal bool Water;
        internal Vector3 Position;
        internal Vector3? Marker;
        internal int Experience;
        internal Shelf Contents;
    }

    private static void InstallRecoveryBags()
    {
        Hook(typeof(Player), "dropBody", nameof(BeforeDropBody), after: nameof(AfterDropBody));
        Hook(typeof(WorldGenerator), "respawnAllEnemies", nameof(HostRespawnsEnemies));
    }

    // On team death the guest also runs Player.onDeath. A second roll of the
    // world population creates unbound animals next to the host's new ones.
    private static bool HostRespawnsEnemies() => !Visiting || !DarkwoodDownedPatch.AllDowned;

    private static IEnumerable<DeathDrop> SceneBodies() =>
        Resources.FindObjectsOfTypeAll<DeathDrop>().Where(body =>
            body && body.gameObject.scene == UnityEngine.SceneManagement.SceneManager.GetActiveScene());

    private static void BeforeDropBody(out HashSet<int> __state)
    {
        __state = Visiting && bookOnline
            ? new HashSet<int>(SceneBodies().Select(d => d.GetInstanceID()))
            : null;
    }

    private static void AfterDropBody(HashSet<int> __state)
    {
        if (__state == null || !Visiting || !bookOnline) return;
        foreach (var body in SceneBodies())
        {
            if (__state.Contains(body.GetInstanceID())) continue;
            var inventory = body.GetComponent<Inventory>();
            if (!inventory || recoveries.ContainsKey(inventory)) continue;
            ulong key;
            do { key = TextKey("recovery|" + Guid.NewGuid().ToString("N")); } while (mine.Rows.ContainsKey(key));
            recoveries.Add(inventory, key);
            SaveRecovery(inventory);
        }
    }

    private static void TickRecoveries()
    {
        if (!Visiting || recoveries.Count == 0 || !Player.Instance) return;
        var open = Player.Instance.openedItemInventory;
        if (open && recoveries.ContainsKey(open) && Singleton<Controller>.Instance &&
            InvItemClass.isNull(Singleton<Controller>.Instance.pickedUpItem)) SaveRecovery(open);
    }

    private static void SaveRecovery(Inventory inventory)
    {
        if (!bookOnline || !Visiting || !inventory || !recoveries.TryGetValue(inventory, out ulong key)) return;
        try
        {
            var body = inventory.GetComponent<DeathDrop>();
            if (!body) return;
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write((byte)Source.Recovery);
            bool available = inventory.getAllItems().Count > 0;
            w.Write(available);
            if (available)
            {
                w.Write(Game.CurrentScene);
                w.Write(body.name.Contains("deathDrop_water"));
                WritePos(w, body.transform.position);
                w.Write(body.expAmount);
                w.Write(body.additionalMapMarker != null);
                if (body.additionalMapMarker) WritePos(w, body.additionalMapMarker.transform.position);
                new Shelf(inventory).Save(w);
            }
            var row = stream.ToArray();
            if (mine.Rows.TryGetValue(key, out var old) && old.SequenceEqual(row)) return;
            ValidateRow(row);
            Keep(key, row);
            PushBag();
            Log.LogInfo($"[Together] Saved guest recovery bag, occupied slots {inventory.getAllItems().Count}.");
        }
        catch (Exception error) { Warning("Saving a recovery bag", error); }
    }

    private static RecoveryBag ReadRecovery(byte[] data)
    {
        using var r = new BinaryReader(new MemoryStream(data, false));
        if (r.ReadByte() != (byte)Source.Recovery) throw new InvalidDataException();
        RecoveryBag bag = null;
        if (r.ReadBoolean())
        {
            bag = new RecoveryBag
            {
                Scene = Short(r),
                Water = r.ReadBoolean(),
                Position = ReadPos(r),
                Experience = Range(r.ReadInt32(), 0, 10000000)
            };
            if (r.ReadBoolean()) bag.Marker = ReadPos(r);
            bag.Contents = new Shelf(r, 1024);
        }
        if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException();
        return bag;
    }

    private static void RestoreRecoveries()
    {
        if (!Visiting || !bookOnline) return;
        // A newly downloaded world can already contain the host's recovery
        // bags. They are never part of the shared entity set or guest saves.
        foreach (var body in SceneBodies().ToArray())
        {
            var inventory = body.GetComponent<Inventory>();
            if (inventory && recoveries.ContainsKey(inventory)) continue;
            UnityEngine.Object.Destroy(body.gameObject);
        }
        foreach (var entry in mine.Rows)
        {
            if (entry.Value.Length < 2 || entry.Value[0] != (byte)Source.Recovery ||
                recoveries.ContainsValue(entry.Key)) continue;
            GameObject go = null;
            try
            {
                var bag = ReadRecovery(entry.Value);
                if (bag == null || bag.Scene != Game.CurrentScene) continue;
                var rotation = Quaternion.Euler(90, 0, 0);
                go = Core.AddPrefab(bag.Water ? "Objects/_Unique/deathDrop_water" : "Objects/_Unique/deathDrop",
                    bag.Position, rotation, Core.ItemContainer, false);
                var inventory = go.GetComponent<Inventory>();
                var body = go.GetComponent<DeathDrop>();
                inventory.initSlots(true);
                inventory.slots = MakeSlots(inventory, bag.Contents.Items);
                body.expAmount = bag.Experience;
                if (bag.Marker.HasValue)
                    body.additionalMapMarker = Core.AddPrefab("Objects/_Unique/deathDrop_marker",
                        bag.Marker.Value, rotation, null, false);
                recoveries.Add(inventory, entry.Key);
                Log.LogInfo($"[Together] Restored guest recovery bag, occupied slots {inventory.getAllItems().Count}.");
            }
            catch (Exception error)
            {
                if (go) UnityEngine.Object.Destroy(go);
                Warning("Restoring a recovery bag", error);
            }
        }
    }
}
