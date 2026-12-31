using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.Entities;

/// <summary>Runtime entity lifecycle.</summary>
public enum RuntimeEntityLifecycleState
{
    /// <summary>Registered and awaiting delivery when a player comes into range.</summary>
    Pending = 0,
    /// <summary>The client has created a proxy.</summary>
    Spawned = 1,
    /// <summary>Removed from the scene.</summary>
    Despawned = 2
}

/// <summary>
/// Track runtime entities separately from persistent map objects.
/// </summary>
public sealed class RuntimeEntityRegistry
{
    private ulong _nextId = 1;
    private readonly Dictionary<ulong, RuntimeEntityRecord> _alive = new Dictionary<ulong, RuntimeEntityRecord>();

    public int Count => _alive.Count;
    public ulong NextId => _nextId;
    public IEnumerable<RuntimeEntityRecord> Alive => _alive.Values;

    /// <summary>Allocate a new runtime ID on the host.</summary>
    public ulong Allocate() => _nextId++;

    /// <summary>Reject duplicate registrations.</summary>
    public bool Register(RuntimeEntityRecord record)
    {
        if (_alive.ContainsKey(record.Id)) return false;
        _alive.Add(record.Id, record);
        return true;
    }

    public bool TryGet(ulong id, out RuntimeEntityRecord record) => _alive.TryGetValue(id, out record);

    /// <summary>Return false if the entity was already removed.</summary>
    public bool Remove(ulong id) => _alive.Remove(id);

    /// <summary>Update the runtime lifecycle state.</summary>
    public bool UpdateState(ulong id, RuntimeEntityLifecycleState state)
    {
        if (!_alive.TryGetValue(id, out var record)) return false;
        _alive[id] = record.WithState(state);
        return true;
    }

    /// <summary>Attach the host object or guest proxy.</summary>
    public bool TryAttachInstance(ulong id, object instance)
    {
        if (!_alive.TryGetValue(id, out var record)) return false;
        _alive[id] = record.WithInstance(instance);
        return true;
    }

    /// <summary>Clear the scene without reusing allocated IDs.</summary>
    public void ClearAlive() => _alive.Clear();
}

/// <summary>An active runtime entity and its current lifecycle state.</summary>
public readonly struct RuntimeEntityRecord
{
    public RuntimeEntityRecord(ulong id, RuntimeEntityKind kind, string prototypeId, string scene, long serverTick,
        RuntimeEntityLifecycleState state = RuntimeEntityLifecycleState.Pending, object? localInstance = null)
    {
        Id = id;
        Kind = kind;
        PrototypeId = prototypeId ?? string.Empty;
        Scene = scene ?? string.Empty;
        ServerTick = serverTick;
        State = state;
        LocalInstance = localInstance;
    }

    public ulong Id { get; }
    public RuntimeEntityKind Kind { get; }
    public string PrototypeId { get; }
    public string Scene { get; }
    public long ServerTick { get; }
    /// <summary>Current lifecycle state.</summary>
    public RuntimeEntityLifecycleState State { get; }
    /// <summary>The native source object or its local proxy.</summary>
    public object? LocalInstance { get; }

    public RuntimeEntityRecord WithState(RuntimeEntityLifecycleState state) =>
        new RuntimeEntityRecord(Id, Kind, PrototypeId, Scene, ServerTick, state, LocalInstance);

    public RuntimeEntityRecord WithInstance(object? instance) =>
        new RuntimeEntityRecord(Id, Kind, PrototypeId, Scene, ServerTick, State, instance);
}
