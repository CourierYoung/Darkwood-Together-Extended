using System.Collections.Generic;

namespace DarkwoodMultiplayerFramework.Core;

/// <summary>
/// Track one-shot effects per player until despawn so re-entering range cannot replay them.
/// </summary>
public sealed class RuntimeEventDispatch
{
    private readonly Dictionary<ulong, HashSet<int>> _sent = new Dictionary<ulong, HashSet<int>>();

    /// <summary>Return true on first delivery to this player.</summary>
    public bool TryMark(ulong eventId, int peer)
    {
        if (!_sent.TryGetValue(eventId, out var set))
        {
            set = new HashSet<int>();
            _sent[eventId] = set;
        }
        return set.Add(peer);
    }

    /// <summary>Check whether this player has received the event.</summary>
    public bool WasSent(ulong eventId, int peer) => _sent.TryGetValue(eventId, out var set) && set.Contains(peer);

    /// <summary>Remove delivery records on despawn.</summary>
    public void ClearPeer(int peer) { foreach (var recipients in _sent.Values) recipients.Remove(peer); }
    public void ClearEvent(ulong eventId) => _sent.Remove(eventId);

    /// <summary>Reset on session or scene changes.</summary>
    public void Clear() => _sent.Clear();
}
