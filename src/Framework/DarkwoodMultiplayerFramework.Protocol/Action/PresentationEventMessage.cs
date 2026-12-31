namespace DarkwoodMultiplayerFramework.Protocol;

// Broadcast transient presentation events using a common message format.
// Deduplicate briefly by kind, target and data.
public readonly struct PresentationEventMessage
{
    public PresentationEventMessage(byte kind, string target, string data)
    { Kind = kind; Target = target ?? string.Empty; Data = data ?? string.Empty; }
    public byte Kind { get; }
    public string Target { get; }
    public string Data { get; }
}
