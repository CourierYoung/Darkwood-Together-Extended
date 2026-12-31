// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Linq;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.Network;

internal interface IBacklog
{
    int Bytes { get; }
    int Frames { get; }
    void FinishFrame();
}

internal interface IQueues
{
    IBacklog? QueueFor(int peer);
}

// The Unity thread owns sockets, framing and callbacks. Each Tick has a byte budget
// as well as a frame budget so a slow reader cannot stall the rest of the party.
internal sealed class LanPipe : IDisposable, IBacklog
{
    internal const int MaxFrame = 512 * 1024;
    private readonly Socket socket;
    private readonly Queue<byte[]> queue = new Queue<byte[]>();
    private readonly byte[] prefix = new byte[4];
    private readonly byte[] batch = new byte[8192];
    private byte[]? incoming;
    private int read, written;
    internal bool Closed { get; private set; }
    public int Bytes { get; private set; }
    public int Frames => queue.Count;
    internal float OpenedAt { get; } = Time.realtimeSinceStartup;
    internal float LastActivity { get; private set; } = Time.realtimeSinceStartup;

    internal LanPipe(Socket socket)
    {
        this.socket = socket;
        socket.NoDelay = true;
        socket.Blocking = false;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
    }

    private static bool WouldBlock(SocketError error) =>
        error == SocketError.WouldBlock || error == SocketError.IOPending || error == SocketError.NoBufferSpaceAvailable;

    internal void Push(ArraySegment<byte> payload)
    {
        if (Closed) return;
        int n = payload.Count;
        if (n < 1 || n > MaxFrame) throw new InvalidDataException("Packet size outside the LAN limit.");
        if (Bytes > 8 * 1024 * 1024 - n || queue.Count >= 4096) { Dispose(); return; }
        byte[] framed = new byte[n + 4];
        framed[0] = (byte)(n >> 24);
        framed[1] = (byte)(n >> 16);
        framed[2] = (byte)(n >> 8);
        framed[3] = (byte)n;
        Buffer.BlockCopy(payload.Array!, payload.Offset, framed, 4, n);
        queue.Enqueue(framed);
        Bytes += framed.Length;
    }

    public void FinishFrame()
    {
        if(Closed || queue.Count==0)return;
        try { Flush(32768); }
        catch(SocketException) { Dispose(); }
    }

    internal void Flush(int budget = 384 * 1024)
    {
        while (!Closed && budget > 0 && queue.Count > 0)
        {
            byte[] first = queue.Peek();
            // Keep TCP_NODELAY on. Combine small frames already available in this
            // update, including their length prefixes. Never wait for more data.
            int offset=written, count=Math.Min(budget,first.Length-written);
            if(queue.Count>1 && count<batch.Length && count<budget)
            {
                int cap=Math.Min(batch.Length,budget), start=written;
                count=0;
                foreach(var packet in queue)
                {
                    int n=Math.Min(cap-count,packet.Length-start);
                    Buffer.BlockCopy(packet,start,batch,count,n);
                    count+=n;
                    if(count==cap)break;
                    start=0;
                }
                first=batch; offset=0;
            }
            int sent = socket.Send(first, offset, count, SocketFlags.None, out var status);
            if (WouldBlock(status)) return;
            if (status != SocketError.Success || sent <= 0) { Dispose(); return; }
            Bytes -= sent;
            budget -= sent;
            while(sent>0)
            {
                int left=queue.Peek().Length-written;
                if(sent<left) { written+=sent; break; }
                sent-=left;queue.Dequeue();written=0;
            }
        }
    }

    internal void Pump(int maxFrames, Action<ArraySegment<byte>> receive)
    {
        Flush();
        int budget = 768 * 1024;
        while (!Closed && maxFrames > 0 && budget > 0)
        {
            byte[] target = incoming ?? prefix;
            int n = socket.Receive(target, read, Math.Min(target.Length - read, budget), SocketFlags.None, out var status);
            if (WouldBlock(status)) break;
            if (status != SocketError.Success || n <= 0) { Dispose(); break; }
            LastActivity = Time.realtimeSinceStartup;
            read += n;
            budget -= n;
            if (read != target.Length) continue;
            read = 0;
            if (incoming == null)
            {
                int length = (prefix[0] << 24) | (prefix[1] << 16) | (prefix[2] << 8) | prefix[3];
                if (length <= 0 || length > MaxFrame) { Dispose(); break; }
                incoming = new byte[length];
                continue;
            }
            incoming = null;
            maxFrames--;
            receive(new ArraySegment<byte>(target));
        }
        if (Time.realtimeSinceStartup - LastActivity > 180f) Dispose();
    }

    public void Dispose()
    {
        if (Closed) return;
        Closed = true;
        socket.Dispose();
        queue.Clear();
        incoming = null;
        Bytes = 0;
    }
}

internal sealed class LanClientTransport : ITransport, IConnectErrorSource, IQueues
{
    private Socket? opening;
    private IAsyncResult? connecting;
    private float deadline;
    private LanPipe? pipe;
    public string? ConnectError { get; private set; }
    public bool IsConnected => pipe != null && !pipe.Closed;
    public TransportCapabilities Capabilities => TransportCapabilities.Reliable;
    public event Action? Connected;
    public event Action<ArraySegment<byte>>? DataReceived;
    public event Action? Disconnected;
    public IBacklog? QueueFor(int id) => pipe;

    public void Connect(string address, ushort port)
    {
        Stop();
        ConnectError = null;
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Use an IPv4 host address.");
        opening = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        deadline = Time.realtimeSinceStartup + 15f;
        connecting = opening.BeginConnect(ip, port, null, null);
    }

    public void Send(ArraySegment<byte> payload, TransportChannel channel = TransportChannel.ReliableGameplay) =>
        (pipe ?? throw new IOException("No connection to the host.")).Push(payload);

    public void Tick(int processLimit = 100)
    {
        if (opening != null && connecting != null)
        {
            if (!connecting.IsCompleted)
            {
                if (Time.realtimeSinceStartup >= deadline) Fail("TCP_CONNECT_TIMEOUT");
                return;
            }
            try
            {
                opening.EndConnect(connecting);
                pipe = new LanPipe(opening);
                opening = null;
                connecting = null;
                Connected?.Invoke();
            }
            catch (SocketException error) { Fail(ConnectionErrors.SocketCode(error.SocketErrorCode)); return; }
        }
        var current = pipe;
        if (current == null) return;
        try { current.Pump(processLimit, packet => DataReceived?.Invoke(packet)); }
        catch (SocketException) { current.Dispose(); }
        if (pipe == current && current.Closed) Fail("TRANSPORT_DISCONNECTED");
    }

    private void Fail(string reason)
    {
        ConnectError = reason;
        Stop();
        Disconnected?.Invoke();
    }

    public void Stop()
    {
        opening?.Dispose(); opening = null; connecting = null;
        pipe?.Dispose(); pipe = null;
    }
    public void Dispose() => Stop();
}

internal sealed class LanServerTransport : IServerTransport, IQueues
{
    private readonly Dictionary<int, LanPipe> peers = new Dictionary<int, LanPipe>();
    private readonly List<int> closed = new List<int>();
    private TcpListener? listener;
    private int counter;
    public bool IsActive => listener != null;
    public TransportCapabilities Capabilities => TransportCapabilities.Reliable;
    public event Action<int>? Connected;
    public event Action<int, ArraySegment<byte>>? DataReceived;
    public event Action<int>? Disconnected;
    public IBacklog? QueueFor(int id) => peers.TryGetValue(id, out var stream) ? stream : null;

    public void Start(ushort port)
    {
        Stop();
        listener = new TcpListener(DarkwoodMultiplayerFramework.DarkwoodAdapter.CoopRooms.Discovery.BindAddress, port);
        try { listener.Start(12); }
        catch { Stop(); throw; }
    }

    public void Send(int id, ArraySegment<byte> payload, TransportChannel channel = TransportChannel.ReliableGameplay)
    {
        if (peers.TryGetValue(id, out var stream)) stream.Push(payload);
    }

    public void Disconnect(int id)
    {
        if (!peers.TryGetValue(id, out var stream)) return;
        try { stream.Flush(); } catch (SocketException) { }
        finally { stream.Dispose(); }
    }

    public void Tick(int processLimit = 100)
    {
        if (listener == null || processLimit < 1) return;
        for (int i = 0; listener != null && i < 4 && listener.Pending(); i++)
        {
            var socket = listener.AcceptSocket();
            if (peers.Count >= 12) { socket.Dispose(); continue; }
            var id = ++counter;
            peers[id] = new LanPipe(socket);
            Connected?.Invoke(id);
        }
        if (peers.Count == 0) return;
        closed.Clear();
        foreach (var id in peers.Keys.ToArray())
        {
            if (!peers.TryGetValue(id, out var stream)) continue;
            try { stream.Pump(processLimit, packet => DataReceived?.Invoke(id, packet)); }
            catch (SocketException) { stream.Dispose(); }
            if (stream.Closed) closed.Add(id);
        }
        foreach (var id in closed)
            if (peers.Remove(id)) Disconnected?.Invoke(id);
    }

    public void Stop()
    {
        listener?.Stop(); listener = null;
        foreach (var stream in peers.Values) stream.Dispose();
        peers.Clear();
    }
    public void Dispose() => Stop();
}
