using System;

namespace DarkwoodMultiplayerFramework.Core;

/// <summary>
/// Allow a few missing runtime objects, but stop loading if the client registry is incomplete.
/// </summary>
public static class SnapshotTolerance
{
    /// <summary>Allow at most ten failures and at most five percent of the total.</summary>
    public static bool Tolerate(int failed, int total)
        => failed <= Math.Max(10, Math.Max(1, total * 5 / 100));
}
