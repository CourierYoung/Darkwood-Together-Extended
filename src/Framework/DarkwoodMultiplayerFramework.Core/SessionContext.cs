namespace DarkwoodMultiplayerFramework.Core;

/// <summary>
/// Use this context for session state instead of inferring roles from transport objects.
/// </summary>
public sealed class SessionContext
{
    /// <summary>Local role.</summary>
    public MultiplayerRole Role { get; set; } = MultiplayerRole.Disconnected;

    /// <summary>Current connection state.</summary>
    public ConnectionState State { get; set; } = ConnectionState.Disconnected;

    /// <summary>Local player ID, zero for the host or assigned during the handshake.</summary>
    public int LocalPeerId { get; set; } = -1;

    /// <summary>Session ID created by the host and sent during the handshake.</summary>
    public System.Guid SessionId { get; set; }

    /// <summary>Active scene name.</summary>
    public string Scene { get; set; } = string.Empty;

    /// <summary>Most recent handshake or connection error.</summary>
    public string Error { get; set; } = string.Empty;

    public bool IsHost => Role == MultiplayerRole.Host;
    public bool IsClient => Role == MultiplayerRole.Client;
    public bool IsActive => Role != MultiplayerRole.Disconnected;

    /// <summary>True once the host is listening or the guest has completed the handshake.</summary>
    public bool IsMultiplayerActive { get; set; }

    /// <summary>Reset to the disconnected state.</summary>
    public void Reset()
    {
        Role = MultiplayerRole.Disconnected;
        State = ConnectionState.Disconnected;
        LocalPeerId = -1;
        SessionId = System.Guid.Empty;
        Scene = string.Empty;
        Error = string.Empty;
        IsMultiplayerActive = false;
    }
}
