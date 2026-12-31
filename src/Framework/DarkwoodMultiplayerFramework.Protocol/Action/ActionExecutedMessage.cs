namespace DarkwoodMultiplayerFramework.Protocol;

// Notify clients that the host completed a native action so they can replay its effects.
public readonly struct ActionExecutedMessage
{
    public ActionExecutedMessage(ulong entityValue, bool persistent, byte actionKey, byte[] param, long tick, int actorId)
    {
        EntityValue = entityValue; Persistent = persistent; ActionKey = actionKey;
        Param = param ?? System.Array.Empty<byte>(); Tick = tick; ActorId = actorId;
    }
    public ulong EntityValue { get; }
    public bool Persistent { get; }
    public byte ActionKey { get; }
    public byte[] Param { get; }
    public long Tick { get; }
    public int ActorId { get; }
}
