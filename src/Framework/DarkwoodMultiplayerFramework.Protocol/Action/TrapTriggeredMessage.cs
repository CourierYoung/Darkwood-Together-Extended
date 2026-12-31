namespace DarkwoodMultiplayerFramework.Protocol;

// Report local trap closure to the host.
public readonly struct TrapTriggeredMessage
{
    public TrapTriggeredMessage(ulong entityValue, bool persistent)
    { EntityValue = entityValue; Persistent = persistent; }
    public ulong EntityValue { get; }
    public bool Persistent { get; }
}
