using System;
using System.IO;
using System.Text;

namespace DarkwoodMultiplayerFramework.Protocol;

public enum RuntimeEntityKind : byte
{
    /// <summary>Invalid on the wire.</summary>
    Unknown = 0,
    /// <summary>An item created during play that can be collected.</summary>
    DroppedItem = 1,
    /// <summary>An enemy spawned during play.</summary>
    Enemy = 2,
    /// <summary>A dead enemy's body.</summary>
    Corpse = 3,
    /// <summary>A lootable object created by an event or death.</summary>
    LootContainer = 4,
}

/// <summary>Reason for removing a runtime entity.</summary>
public enum RuntimeEntityDespawnReason : byte
{
    Unknown = 0,
    /// <summary>Collected into inventory.</summary>
    Collected = 1,
    /// <summary>Enemy killed.</summary>
    Died = 2,
    /// <summary>Destroyed by a player.</summary>
    Destroyed = 3,
    /// <summary>Other causes, including scene cleanup.</summary>
    Other = 255,
}

/// <summary>
/// Announce a runtime spawn with an ID allocated by the host.
/// </summary>
public readonly struct RuntimeEntitySpawnMessage
{
#if TOGETHER
    // An actor and its loot have distinct replication IDs on one GameObject.
    public ulong LootOwner { get; } = 0;
    public bool LootOwnerPersistent { get; } = false;
    public RuntimeEntitySpawnMessage(RuntimeEntitySpawnMessage message, ulong owner, bool persistent)
    {
        this = message;
        LootOwner = owner;
        LootOwnerPersistent = persistent;
    }
#endif
    public RuntimeEntitySpawnMessage(ulong runtimeEntityId,RuntimeEntityKind kind,string prototypeId,string scene,float x,float y,float z,float qx,float qy,float qz,float qw,byte[] initialState,long serverTick)
    {RuntimeEntityId=runtimeEntityId;Kind=kind;PrototypeId=prototypeId;Scene=scene;X=x;Y=y;Z=z;Qx=qx;Qy=qy;Qz=qz;Qw=qw;InitialState=initialState??Array.Empty<byte>();ServerTick=serverTick;}
    public ulong RuntimeEntityId {get;}
    public RuntimeEntityKind Kind {get;}
    public string PrototypeId {get;}
    public string Scene {get;}
    public float X {get;} public float Y {get;} public float Z {get;}
    public float Qx {get;} public float Qy {get;} public float Qz {get;} public float Qw {get;}
    public byte[] InitialState {get;}
    public long ServerTick {get;}
}

/// <summary>Announce the removal of a runtime entity.</summary>
public readonly struct RuntimeEntityDespawnMessage
{
    public RuntimeEntityDespawnMessage(ulong runtimeEntityId,long serverTick,RuntimeEntityDespawnReason reason)
    {RuntimeEntityId=runtimeEntityId;ServerTick=serverTick;Reason=reason;}
    public ulong RuntimeEntityId {get;}
    public long ServerTick {get;}
    public RuntimeEntityDespawnReason Reason {get;}
}

/// <summary>Reconnect clients and load the new save after a host scene change.</summary>
