using System.Collections.Generic;
using System.Globalization;
using System.Text;
using DarkwoodMultiplayerFramework.Core;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed class DarkwoodEntityScanner
{
    private static SaveableObject? SaveOwner(Component source)
    {
#if TOGETHER
        // When a chunk is asleep, omitting inactive ancestors picks a different
        // tree or location on the guest than it did when the host saved it.
        return source.GetComponentInParent<SaveableObject>(true);
#else
        return source.GetComponent<SaveableObject>() ?? source.GetComponentInParent<SaveableObject>();
#endif
    }

#if TOGETHER
    // These unused trailer props exist during world generation but the game
    // removes them when it reloads a save. Neither is an interactive corpse.
    // Recovery bags belong to the player who died. Their map markers and
    // contents must never enter the shared entity manifest.
    internal static bool LocalOnly(Component source) =>
        // The trading trays move with the local UI and have no world identity.
        (source is Inventory tray && (tray.invType == Inventory.InvType.shopExchangePlayer ||
           tray.invType == Inventory.InvType.shopExchangeTrader)) ||
        (source is Item || source is Inventory) &&
        (source.GetComponent<DeathDrop>() != null ||
         source.name == "deadbody_animal_border_main_cottageTrailer_01" ||
         source.name == "ravens_border_main_cottageTrailer_01");
#endif

    public IEnumerable<Component> ScanScene()
    {
        var seen = new HashSet<int>();
        foreach (var root in UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects())
        {
            // Loot preparation yields between batches. A chapter or dream transition
            // may have destroyed entries from the original scene snapshot.
            if (root == null) continue;
            if (root.name.StartsWith("RemotePlayer_", System.StringComparison.Ordinal) ||
                root.name.StartsWith("DarkwoodMultiplayer", System.StringComparison.Ordinal))
                continue;

            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (component == null) continue;
                var isTarget = component is Character || component is Door || component is Window || component is Item || component is Inventory;
                // Register standalone lights even when they have no parent item.
                if (!isTarget && component is ItemLight && component.GetComponentInParent<Item>(true) == null)
                    isTarget = true;
                if (!isTarget) continue;
                if (component is Character && component.GetComponentInParent<Player>(true) != null)
                    continue;
                if (component is Inventory && component.GetComponentInParent<Player>(true) != null)
                    continue;
#if TOGETHER
                if (LocalOnly(component)) continue;
#endif
                if (seen.Add(component.GetInstanceID()))
                    yield return component;
            }
        }
    }
    private static string BindingPath(SaveableObject? owner, Component target)
    {
        var path = owner != null ? RelativePath(owner.transform, target.transform) : string.Empty;
#if TOGETHER
        // The same prefab may own two inventories at identical coordinates.
        // Preserve the existing save ID and disambiguate the network entry only.
        int index = ComponentOrdinal(target);
        if (index > 0) path += "|component:" + index.ToString(CultureInfo.InvariantCulture);
#endif
        return path;
    }

    /// <summary>Local binding candidates in the same order as the component array.</summary>
    public DarkwoodMultiplayerFramework.Protocol.LocalEntityCandidate[] BuildLocalCandidates(out Component[] components)
    {
        var list = new System.Collections.Generic.List<DarkwoodMultiplayerFramework.Protocol.LocalEntityCandidate>();
        var comps = new System.Collections.Generic.List<Component>();
        foreach (var c in ScanScene())
        {
            var saveable = SaveOwner(c);
            var uid = saveable != null && saveable.uniqueId > 0 ? saveable.uniqueId : 0L;
            var path = BindingPath(saveable, c);
            var p = c.transform.position;
            list.Add(new DarkwoodMultiplayerFramework.Protocol.LocalEntityCandidate(DarkwoodEntityStateAdapter.Kind(c), c.GetType().Name, uid, path, c.name, p.x, p.y, p.z));
            comps.Add(c);
        }
        components = comps.ToArray();
        return list.ToArray();
    }

    /// <summary>Host descriptor for the binding manifest.</summary>
    public DarkwoodMultiplayerFramework.Protocol.EntityBindingEntryWire[] BuildAuthoritativeDescriptors(System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<DarkwoodMultiplayerFramework.Core.EntityId, Component>> entities)
    {
        var list = new System.Collections.Generic.List<DarkwoodMultiplayerFramework.Protocol.EntityBindingEntryWire>();
        foreach (var pair in entities)
        {
            var component = pair.Value;
            if (component == null || component.gameObject == null) continue;
            var saveable = SaveOwner(component);
            var uid = saveable != null && saveable.uniqueId > 0 ? saveable.uniqueId : 0L;
            var path = BindingPath(saveable, component);
            var p = component.transform.position;
            list.Add(new DarkwoodMultiplayerFramework.Protocol.EntityBindingEntryWire(pair.Key.Value, DarkwoodEntityStateAdapter.Kind(component), component.GetType().Name, uid, path, component.name, p.x, p.y, p.z));
        }
        return list.ToArray();
    }

    public EntityId ToPersistentId(Component component)
    {
        var saveable = SaveOwner(component);
        var componentOrdinal = ComponentOrdinal(component);
        string signature;
        if (!global::Core.mainMenu && global::Core.currentProfile != null && saveable != null && saveable.uniqueId > 0)
            signature = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "|" + component.GetType().FullName + "|uid:" + saveable.uniqueId.ToString(CultureInfo.InvariantCulture) + "|" + RelativePath(saveable.transform, component.transform) + "|component:" + componentOrdinal.ToString(CultureInfo.InvariantCulture);
        else
        {
            var p = component.transform.position;
            var enemy = component as Character;
            if (enemy != null && enemy.spawnPoint.sqrMagnitude > 0.001f) p = enemy.spawnPoint;
            signature = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "|" + component.GetType().FullName + "|" + HierarchyPath(component.transform) + "|component:" + componentOrdinal.ToString(CultureInfo.InvariantCulture) + "|" + Q(p.x) + "," + Q(p.y) + "," + Q(p.z);
        }
        return new EntityId(Fnv1a(signature), true);
    }
    // A location generated after the join snapshot has no shared save UID yet.
    // Scope each component to the prefab hierarchy, independent of Unity instance ids.
    internal static EntityId InstanceId(string name, Transform location, Component c)
    {
        var key = "instance|" + name + "|" + RelativePath(location, c.transform) +
            "|" + c.GetType().Name + "|" + ComponentOrdinal(c).ToString(CultureInfo.InvariantCulture);
        return new EntityId(Fnv1a(key), true);
    }

    private static string RelativePath(Transform root, Transform target) { var parts = new List<string>(); for (Transform? t = target; t != null && t != root; t = t.parent) parts.Add(IndexedName(t)); parts.Reverse(); return parts.Count == 0 ? "." : string.Join("/", parts.ToArray()); }
    private static string HierarchyPath(Transform target) { var parts = new List<string>(); for (Transform? t = target; t != null; t = t.parent) parts.Add(IndexedName(t)); parts.Reverse(); return string.Join("/", parts.ToArray()); }
    private static string IndexedName(Transform target)
    {
        string name = target.name;
        int index = target.GetSiblingIndex();
        int ordinal = 0;
        var parent = target.parent;
        // Count same-name siblings before this object. Root enumeration belongs
        // only to a root object, never to a non-matching child in the loop.
        if (parent != null)
        {
            for (int i = 0; i < index; ++i)
                if (parent.GetChild(i).name == name) ++ordinal;
        }
        else if (index > 0)
        {
            foreach (var root in target.gameObject.scene.GetRootGameObjects())
            {
                if (root.transform == target) break;
                if (root.name == name) ++ordinal;
            }
        }
        return name + "#" + ordinal.ToString(CultureInfo.InvariantCulture);
    }
    private static int ComponentOrdinal(Component component)
    {
        var ordinal=0;foreach(var candidate in component.gameObject.GetComponents(component.GetType())){if(ReferenceEquals(candidate,component))return ordinal;ordinal++;}return ordinal;
    }
    private static string Q(float value) => Mathf.RoundToInt(value * 10f).ToString(CultureInfo.InvariantCulture);
    private static ulong Fnv1a(string value) { ulong hash = 14695981039346656037UL; foreach (var b in Encoding.UTF8.GetBytes(value)) { hash ^= b; hash *= 1099511628211UL; } return hash == 0 ? 1UL : hash; }
}
