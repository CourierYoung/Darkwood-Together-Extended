// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        private static readonly Dictionary<int, BulkPace> sending = new Dictionary<int, BulkPace>();
        private static void EndBulk(int peer)
        {
            if (sending.TryGetValue(peer, out var pace) && pace.Stops > 0)
                Log.LogInfo($"[Together] Peer {peer} transfer peak {pace.Largest} bytes, paused {pace.Stops} times.");
            sending.Remove(peer);
        }

        internal static bool HoldBulk(int peer)
        {
            if (!Hosting || !Connected.Contains(peer)) return false;
            var queue = CoopRooms.QueueFor(peer);
            if (queue == null) return false;
            if (queue.Bytes>0 && queue is DarkwoodMultiplayerFramework.Network.SteamLink steam && steam.QueueMs>=80) return true;
            if (!sending.TryGetValue(peer, out var pace)) sending.Add(peer, pace = new BulkPace());
            return pace.Sample(queue.Bytes, queue.Frames);
        }
    }
}
