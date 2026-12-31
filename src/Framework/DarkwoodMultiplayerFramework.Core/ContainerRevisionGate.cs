namespace DarkwoodMultiplayerFramework.Core;

/// <summary>
/// Accept a container update only when its revision is exactly one past the host revision. On conflict, send the host state back.
/// </summary>
public static class ContainerRevisionGate
{
    /// <summary>Check the proposed revision and return the next accepted version.</summary>
    public static bool TryAdvance(ulong expected, ulong current, out ulong next)
    {
        next = current;
        if (current == ulong.MaxValue || expected != current + 1) return false;
        next = current + 1;
        return true;
    }
}
