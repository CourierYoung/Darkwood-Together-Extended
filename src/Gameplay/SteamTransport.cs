// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Steamworks;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodTogether;
using UnityEngine;
using State = Steamworks.ESteamNetworkingConnectionState;
using SteamSockets = Steamworks.SteamNetworkingSockets;

namespace DarkwoodMultiplayerFramework.Network;

// SteamManager owns Steam API initialization and the callback pump. We only own
// the handles created by this session. Each Steam message contains one game packet.
internal sealed class SteamLink : IBacklog, IDisposable
{
    internal const int Port = 217;
    internal readonly HSteamNetConnection Handle;
    internal readonly CSteamID Owner;
    internal bool Online;
    internal bool Closed;
    private readonly IntPtr[] buffer = new IntPtr[1];
    private readonly Queue<byte[]> pending = new Queue<byte[]>();
    private int queued, buffered;
    private const uint SpeechTag = 0x31564144; // DAV1, distinct from every game envelope
    private const int SpeechLimit = 512;
    private int voiceSent, voiceSkipped, voiceReceived, peakPending, peakPing, peakUnacked;
    internal int QueueMs { get; private set; }
    private long peakQueueUs;
    private float nextReport = Time.realtimeSinceStartup + 15f;
    public int Bytes => queued + buffered;
    public int Frames => pending.Count;
    internal readonly float Created = Time.realtimeSinceStartup;
    internal SteamLink(HSteamNetConnection handle, CSteamID owner)
    {
        Handle = handle;
        Owner = owner;
        if (handle == HSteamNetConnection.Invalid) throw new IOException("Steam did not create a connection.");
    }

    internal void Queue(ArraySegment<byte> bytes)
    {
        if (Closed) return;
        if (bytes.Count < 1 || bytes.Count > LanPipe.MaxFrame || queued + bytes.Count > 8 * 1024 * 1024 || Frames >= 4096)
        { Dispose(); return; }
        byte[] packet;
        if (bytes.Offset == 0 && bytes.Count == bytes.Array!.Length)
            packet = bytes.Array;
        else
        {
            packet = new byte[bytes.Count];
            Buffer.BlockCopy(bytes.Array!, bytes.Offset, packet, 0, bytes.Count);
        }
        pending.Enqueue(packet);
        queued += packet.Length;
    }

    // One independently decodable 40 ms packet, only on the already
    // authenticated Steam connection. Never advance the ordered game sequence
    // for a packet which may be dropped or reordered. Never retry old audio.
    internal bool TrySpeech(Guid room, byte[] payload)
    {
        if (Closed || !Online || room == Guid.Empty || payload.Length + 20 > SpeechLimit) return false;
        var packet = new byte[20 + payload.Length];
        Buffer.BlockCopy(BitConverter.GetBytes(SpeechTag), 0, packet, 0, 4);
        Buffer.BlockCopy(room.ToByteArray(), 0, packet, 4, 16);
        Buffer.BlockCopy(payload, 0, packet, 20, payload.Length);
        var pinned = GCHandle.Alloc(packet, GCHandleType.Pinned);
        try
        {
            var result = SteamSockets.SendMessageToConnection(Handle, pinned.AddrOfPinnedObject(),
                (uint)packet.Length, Constants.k_nSteamNetworkingSend_UnreliableNoDelay, out _);
            if (result == EResult.k_EResultOK) { voiceSent++; return true; }
            voiceSkipped++;
            return false;
        }
        finally { pinned.Free(); }
    }

    public void FinishFrame()
    {
        if(Online && !Closed && pending.Count!=0) SendPending(32768);
    }
    internal void Flush(int peer=-1)
    {
        if (!Online || Closed) return;
        var status = new SteamNetConnectionRealTimeStatus_t();
        var lane = new SteamNetConnectionRealTimeLaneStatus_t();
        if (SteamSockets.GetConnectionRealTimeStatus(Handle, ref status, 0, ref lane) == EResult.k_EResultOK)
        {
            buffered = status.m_cbPendingReliable;
            peakPending = Math.Max(peakPending, Bytes);
            peakQueueUs = Math.Max(peakQueueUs, (long)status.m_usecQueueTime);
            QueueMs = (int)Math.Min(60000,Math.Max(0L,(long)status.m_usecQueueTime/1000));
            peakPing = Math.Max(peakPing,status.m_nPing);
            peakUnacked = Math.Max(peakUnacked,status.m_cbSentUnackedReliable);
            if (Time.realtimeSinceStartup >= nextReport)
            {
                nextReport = Time.realtimeSinceStartup + 15f;
                Fix.Log.LogInfo($"[Net] Steam peer={peer} ping={status.m_nPing}ms peakPing={peakPing}ms peakQueue={peakQueueUs / 1000}ms peakBytes={peakPending} peakUnacked={peakUnacked} qualityIn={status.m_flConnectionQualityLocal:F3} qualityOut={status.m_flConnectionQualityRemote:F3} sentBps={status.m_flOutBytesPerSec:F0} voiceOut={voiceSent} skipped={voiceSkipped} voiceIn={voiceReceived}");
                voiceSent = voiceSkipped = voiceReceived = peakPending = 0;
                peakPing=peakUnacked=0;
                peakQueueUs = 0;
            }
        }
        else buffered = QueueMs = 0;
        SendPending(384*1024);
    }
    private void SendPending(int budget)
    {
        // Let Steam pack small reliable messages from this frame into datagrams.
        // The last send releases the group immediately. No delayed timer and no
        // reordering or dropping of gameplay envelopes (including ping/pong).
        while (budget > 0 && pending.Count > 0)
        {
            var next = pending.Peek();
            var pinned = GCHandle.Alloc(next, GCHandleType.Pinned);
            EResult result;
            try
            {
                result = SteamSockets.SendMessageToConnection(Handle, pinned.AddrOfPinnedObject(), (uint)next.Length,
                    pending.Count==1 || next.Length>=budget ? Constants.k_nSteamNetworkingSend_ReliableNoNagle :
                    Constants.k_nSteamNetworkingSend_Reliable, out _);
            }
            finally { pinned.Free(); }
            if (result == EResult.k_EResultLimitExceeded) return;
            if (result != EResult.k_EResultOK) { Dispose(); return; }
            pending.Dequeue();
            queued -= next.Length;
            buffered += next.Length;
            budget -= next.Length;
        }
    }

    internal void Tick(int peer, int limit, Action<ArraySegment<byte>> receive)
    {
        if (!Online && Time.realtimeSinceStartup - Created > 30f) Dispose();
        if (!Online || Closed) return;
        Flush(peer);
        int left = 768 * 1024;
        while (!Closed && limit-- > 0 && left > 0)
        {
            int count = SteamSockets.ReceiveMessagesOnConnection(Handle, buffer, 1);
            if (count < 0) { Dispose(); return; }
            if (count == 0) break;
            byte[] packet;
            try
            {
                var message = SteamNetworkingMessage_t.FromIntPtr(buffer[0]);
                if (message.m_cbSize <= 0 || message.m_cbSize > LanPipe.MaxFrame || message.m_pData == IntPtr.Zero)
                { Dispose(); return; }
                packet = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, packet, 0, packet.Length);
            }
            finally { SteamNetworkingMessage_t.Release(buffer[0]); buffer[0] = IntPtr.Zero; }
            left -= packet.Length;
            if (packet.Length >= 4 && BitConverter.ToUInt32(packet, 0) == SpeechTag)
            {
                if (packet.Length <= SpeechLimit && Fix.ReceiveSteamVoice(peer, this, packet)) voiceReceived++;
                continue;
            }
            receive(new ArraySegment<byte>(packet));
        }
    }

    internal static bool Ended(State state) =>
        state == State.k_ESteamNetworkingConnectionState_ClosedByPeer ||
        state == State.k_ESteamNetworkingConnectionState_ProblemDetectedLocally;

    public void Dispose() => Close(false);
    internal void Close(bool linger)
    {
        if (Closed) return;
        Closed = true;
        Online = false;
        pending.Clear();
        queued = buffered = 0;
        SteamSockets.CloseConnection(Handle, 1000, "Leaving Darkwood Together", linger);
    }
}

internal sealed class SteamRoomClient : ITransport, IConnectErrorSource, IQueues
{
    private readonly CSteamID owner;
    private Callback<SteamNetConnectionStatusChangedCallback_t>? events;
    private SteamLink? link;
    private bool reported;
    internal SteamRoomClient(CSteamID owner) { this.owner = owner; }
    public bool IsConnected => link?.Online == true && !link.Closed;
    public string? ConnectError => "STEAM_CONNECTION_FAILED";
    public TransportCapabilities Capabilities => TransportCapabilities.Reliable;
    public event Action? Connected;
    public event Action? Disconnected;
    public event Action<ArraySegment<byte>>? DataReceived;
    public IBacklog? QueueFor(int peer) => link;
    public void Connect(string address, ushort port)
    {
        Stop();
        events = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatus);
        var remote = new SteamNetworkingIdentity();
        remote.SetSteamID(owner);
        link = new SteamLink(SteamSockets.ConnectP2P(ref remote, SteamLink.Port, 0, Array.Empty<SteamNetworkingConfigValue_t>()), owner);
    }
    private void OnStatus(SteamNetConnectionStatusChangedCallback_t evt)
    {
        var current = link;
        if (current == null || current.Closed || evt.m_hConn != current.Handle) return;
        if (SteamLink.Ended(evt.m_info.m_eState)) current.Dispose();
        if (evt.m_info.m_eState == State.k_ESteamNetworkingConnectionState_Connected)
        {
            if (evt.m_info.m_identityRemote.GetSteamID() != owner) current.Dispose();
            else current.Online = true;
        }
    }
    public void Send(ArraySegment<byte> data, TransportChannel channel = TransportChannel.ReliableGameplay)
    {
        if (!IsConnected) throw new IOException("Steam host disconnected.");
        link!.Queue(data);
    }
    public void Tick(int processLimit = 100)
    {
        var current = link;
        if (current == null) return;
        if (current.Online && !reported) { reported = true; Connected?.Invoke(); }
        current.Tick(0, processLimit, message => DataReceived?.Invoke(message));
        if (current == link && current.Closed) { Stop(); Disconnected?.Invoke(); }
    }
    public void Stop()
    {
        events?.Dispose(); events = null;
        link?.Dispose(); link = null; reported = false;
    }
    public void Dispose() => Stop();
}

internal sealed class SteamRoomServer : IServerTransport, IQueues
{
    private Callback<SteamNetConnectionStatusChangedCallback_t>? events;
    private HSteamListenSocket listener = HSteamListenSocket.Invalid;
    private int counter;
    private readonly Dictionary<int, SteamLink> peers = new Dictionary<int, SteamLink>();
    private readonly HashSet<int> reported = new HashSet<int>();
    public bool IsActive => listener != HSteamListenSocket.Invalid;
    public TransportCapabilities Capabilities => TransportCapabilities.Reliable;
    public event Action<int>? Connected;
    public event Action<int>? Disconnected;
    public event Action<int, ArraySegment<byte>>? DataReceived;
    public IBacklog? QueueFor(int peer) => peers.TryGetValue(peer, out var link) ? link : null;
    internal ulong PeerId(int peer) => peers.TryGetValue(peer, out var link) ? link.Owner.m_SteamID : 0;
    public void Start(ushort port)
    {
        Stop();
        events = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatus);
        listener = SteamSockets.CreateListenSocketP2P(SteamLink.Port, 0, Array.Empty<SteamNetworkingConfigValue_t>());
        if (!IsActive) throw new IOException("Could not open the Steam room.");
    }
    private void OnStatus(SteamNetConnectionStatusChangedCallback_t evt)
    {
        if (!IsActive) return;
        var connection = evt.m_hConn;
        var state = evt.m_info.m_eState;
        var existing = peers.Values.FirstOrDefault(p => p.Handle == connection);
        if (existing != null)
        {
            if (SteamLink.Ended(state)) existing.Dispose();
            if (state == State.k_ESteamNetworkingConnectionState_Connected && !existing.Closed) existing.Online = true;
            return;
        }
        if (evt.m_info.m_hListenSocket != listener || state != State.k_ESteamNetworkingConnectionState_Connecting) return;
        var user = evt.m_info.m_identityRemote.GetSteamID();
        if (!CoopRooms.Member(user) || peers.Count >= 8 || peers.Values.Any(p => p.Owner == user && !p.Closed) ||
            SteamSockets.AcceptConnection(connection) != EResult.k_EResultOK)
        {
            SteamSockets.CloseConnection(connection, 1001, "Room membership required", false);
            return;
        }
        peers.Add(++counter, new SteamLink(connection, user));
    }
    public void Send(int peer, ArraySegment<byte> data, TransportChannel channel = TransportChannel.ReliableGameplay)
    {
        if (peers.TryGetValue(peer, out var link)) link.Queue(data);
    }
    public void Disconnect(int peer)
    {
        if (!peers.TryGetValue(peer, out var link)) return;
        link.Flush();
        link.Close(true);
    }
    public void Tick(int processLimit = 100)
    {
        if (processLimit <= 0 || peers.Count == 0) return;
        foreach (int id in peers.Keys.ToArray())
        {
            if (!peers.TryGetValue(id, out var link)) continue;
            if (link.Online && reported.Add(id)) Connected?.Invoke(id);
            link.Tick(id, processLimit, packet => DataReceived?.Invoke(id, packet));
            if (link.Closed && peers.Remove(id) && reported.Remove(id)) Disconnected?.Invoke(id);
        }
    }
    public void Stop()
    {
        events?.Dispose(); events = null;
        foreach (var link in peers.Values) link.Dispose();
        peers.Clear();
        reported.Clear();
        if (IsActive) SteamSockets.CloseListenSocket(listener);
        listener = HSteamListenSocket.Invalid;
    }
    public void Dispose() => Stop();
}
