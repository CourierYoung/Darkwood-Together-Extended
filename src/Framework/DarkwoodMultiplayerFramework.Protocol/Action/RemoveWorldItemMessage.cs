namespace DarkwoodMultiplayerFramework.Protocol;

// Ask the host to remove a persistent object already removed locally.
public readonly struct RemoveWorldItemMessage
{
    public RemoveWorldItemMessage(ulong entityValue, bool persistent)
    { EntityValue = entityValue; Persistent = persistent; }
    public ulong EntityValue { get; }
    public bool Persistent { get; }
}
