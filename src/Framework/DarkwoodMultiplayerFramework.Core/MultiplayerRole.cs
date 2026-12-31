namespace DarkwoodMultiplayerFramework.Core;

/// <summary>The local role in the current multiplayer session.</summary>
public enum MultiplayerRole
{
    /// <summary>No session.</summary>
    Disconnected = 0,
    /// <summary>Owns the world, accepts connections and broadcasts changes.</summary>
    Host = 1,
    /// <summary>Applies host state and reports local actions.</summary>
    Client = 2
}
