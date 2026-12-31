namespace DarkwoodMultiplayerFramework.Protocol;

// Replicate host-controlled world events and state.

public readonly struct WorldEventFiredMessage
{
    public WorldEventFiredMessage(string eventName, string payload, long serverTick)
    { EventName = eventName ?? string.Empty; Payload = payload ?? string.Empty; ServerTick = serverTick; }
    /// <summary>Event name, up to 64 bytes.</summary>
    public string EventName { get; }
    /// <summary>Event arguments as JSON or key-value text, up to 2048 bytes.</summary>
    public string Payload { get; }
    public long ServerTick { get; }
}

public readonly struct FlagBoolChangedMessage
{
    public FlagBoolChangedMessage(string flag, bool value) { Flag = flag ?? string.Empty; Value = value; }
    public string Flag { get; }
    public bool Value { get; }
}

public readonly struct FlagIntChangedMessage
{
    public FlagIntChangedMessage(string flag, int value) { Flag = flag ?? string.Empty; Value = value; }
    public string Flag { get; }
    public int Value { get; }
}

public readonly struct ClockStateMessage
{
    public ClockStateMessage(float hourOfDay, int day, bool paused)
    { HourOfDay = hourOfDay; Day = day; Paused = paused; }
    /// <summary>Time of day on the host, in hours from 0 to 24.</summary>
    public float HourOfDay { get; }
    public int Day { get; }
    public bool Paused { get; }
}

public readonly struct RainStateMessage
{
    public RainStateMessage(bool active, float intensity)
    { Active = active; Intensity = intensity; }
    public bool Active { get; }
    public float Intensity { get; }
}
