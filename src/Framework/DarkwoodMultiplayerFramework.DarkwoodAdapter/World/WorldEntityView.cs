using DarkwoodMultiplayerFramework.Core;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter.World;

/// <summary>
/// Read-only view of the components bound to a world entity.
/// </summary>
public readonly struct WorldEntityView
{
    public readonly EntityId Id;
    public readonly Component? Primary;    // Check IsAlive before using a component.
    public readonly GameObject? RootObject; // Root object of the binding.
    public readonly bool HasBinding;
    public readonly byte Kind;           // Uses the same kind values as DarkwoodEntityStateAdapter.

    private WorldEntityView(EntityId id, Component? primary, GameObject? rootObject, bool hasBinding, byte kind)
    {
        Id = id; Primary = primary; RootObject = rootObject; HasBinding = hasBinding; Kind = kind;
    }

    public bool IsRuntime => !Id.IsPersistent;
    public bool IsAlive => RootObject != null || (Primary != null && Primary.gameObject != null);

    /// <summary>Resolve a registered entity by its authoritative ID.</summary>
    public static bool TryCreate(DarkwoodEntityReplication replication, EntityId id, out WorldEntityView view)
    {
        view = default;
        if (replication == null) return false;
        Component? primary = null;
        GameObject? rootObject = null;
        var hasBinding = false;
        if (replication.TryGetComponent(id, out var component))
        {
            primary = component;
        }
        else if (replication.TryGetBinding(id, out var binding))
        {
            hasBinding = true;
            primary = binding.Primary;
            rootObject = binding.Root;
        }
        if (primary == null && rootObject == null) return false;
        if (rootObject == null && primary != null) { try { rootObject = primary.gameObject; } catch { } }
        byte kind = 0;
        if (primary != null) { try { kind = DarkwoodEntityStateAdapter.Kind(primary); } catch { } }
        view = new WorldEntityView(id, primary, rootObject, hasBinding || replication.TryGetBinding(id, out _), kind);
        return true;
    }

    /// <summary>Look up a registered component's entity view.</summary>
    public static bool TryQuery(DarkwoodEntityReplication replication, Component component, out WorldEntityView view)
    {
        view = default;
        if (replication == null || component == null) return false;
        if (!replication.TryGetId(component, out var id)) return false;
        return TryCreate(replication, id, out view);
    }
}
