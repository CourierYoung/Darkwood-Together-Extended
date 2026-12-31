using System;
using System.Collections.Generic;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter.World;

/// <summary>
/// Each adapter captures and restores the state specific to one type of world object.
/// </summary>
public interface IWorldStateAdapter
{
    /// <summary>Match this component. Register specialized adapters first.</summary>
    bool CanHandle(Component component);
    /// <summary>Unique payload schema ID.</summary>
    ushort SchemaId { get; }
    /// <summary>Capture typed state without the transform.</summary>
    byte[] Capture(Component component);
    /// <summary>Compare payloads to filter unchanged deltas.</summary>
    bool HasChanged(byte[] oldState, byte[] newState);
    /// <summary>Applying the same state twice must have the same effect as applying it once.</summary>
    void Apply(Component component, byte[] state);
    /// <summary>Disable local simulation once the guest is ready.</summary>
    void EnterClientProxyMode(Component component);
    /// <summary>Restore simulation on disconnect or scene unload.</summary>
    void ExitClientProxyMode(Component component);
}

/// <summary>Register new schema IDs here to avoid collisions.</summary>
public static class WorldStateSchemas
{
    public const ushort Legacy = 0;       // Legacy fields only.
    public const ushort Character = DarkwoodMultiplayerFramework.Protocol.TypedWorldState.Character;
    public const ushort Door = DarkwoodMultiplayerFramework.Protocol.TypedWorldState.Door;
    public const ushort Window = DarkwoodMultiplayerFramework.Protocol.TypedWorldState.Window;
    public const ushort GenericItem = DarkwoodMultiplayerFramework.Protocol.TypedWorldState.Item;
    public const ushort BearTrap = DarkwoodMultiplayerFramework.Protocol.TypedWorldState.BearTrap;
    public const ushort DroppedItem = 6;
    public const ushort Generator = DarkwoodMultiplayerFramework.Protocol.TypedWorldState.Generator;
    public const ushort Light = DarkwoodMultiplayerFramework.Protocol.TypedWorldState.Light;
}

/// <summary>Register specific adapters before the generic fallback.</summary>
public sealed class WorldStateAdapterRegistry
{
    private readonly List<IWorldStateAdapter> adapters = new List<IWorldStateAdapter>();
    private readonly Dictionary<ushort, Type> componentTypes = new Dictionary<ushort, Type>();
    public void Register(IWorldStateAdapter adapter)
    {
        if (adapter == null) return;
        adapters.RemoveAll(a => a.SchemaId == adapter.SchemaId);
        adapters.Add(adapter);
    }
    /// <summary>Return the first matching adapter or null.</summary>
    public IWorldStateAdapter Resolve(Component component)
    {
        if (component == null) return null;
        foreach (var a in adapters) if (a.CanHandle(component)) return a;
        return null;
    }
    /// <summary>Resolve the adapter for a payload schema.</summary>
    public IWorldStateAdapter ResolveBySchema(ushort schema)
    {
        foreach (var a in adapters) if (a.SchemaId == schema) return a;
        return null;
    }
    /// <summary>Associate each schema with a component type on the owner.
    /// Both capture and replay resolve the component from the same root.</summary>
    public void RegisterComponentType(ushort schema, Type componentType)
    {
        if (componentType == null) return;
        componentTypes[schema] = componentType;
    }
    public Type ComponentTypeForSchema(ushort schema)
    {
        Type t;
        return componentTypes.TryGetValue(schema, out t) ? t : null;
    }
    public IEnumerable<KeyValuePair<ushort, Type>> ComponentTypes => componentTypes;
    public IEnumerable<IWorldStateAdapter> All => adapters;
}
