using System;

namespace DarkwoodMultiplayerFramework.Core;

/// <summary>
/// Only the host advances world revisions, and only for changes that joining clients must replay. Broadcast ticks advance independently.
/// </summary>
public sealed class WorldRevisionManager
{
    public long Current { get; private set; }
    public int WorldEpoch { get; private set; }

    public void Reset(int worldEpoch)
    {
        WorldEpoch = worldEpoch;
        Current = 0;
    }

    /// <summary>Allocate the next revision within this world epoch.</summary>
    public long Next(int worldEpoch)
    {
        if (worldEpoch != WorldEpoch)
        {
            // Start revisions at one when the scene or chapter changes.
            WorldEpoch = worldEpoch;
            Current = 1;
            return Current;
        }
        Current++;
        return Current;
    }

    /// <summary>Accept only nonnegative revisions up to the host's current revision.</summary>
    public bool IsPlausible(long revision, int worldEpoch, out string error)
    {
        if (revision < 0) { error = "revision<0"; return false; }
        if (worldEpoch != WorldEpoch) { error = $"epoch mismatch (host={WorldEpoch}, client={worldEpoch})"; return false; }
        if (revision > Current) { error = $"revision ahead (host={Current}, client={revision})"; return false; }
        error = string.Empty;
        return true;
    }
}
