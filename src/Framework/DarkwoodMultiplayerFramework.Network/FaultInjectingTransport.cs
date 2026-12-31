using System;
using System.Collections.Generic;
using System.Threading;

namespace DarkwoodMultiplayerFramework.Network;

/// <summary>Optional transport faults. Zero disables a numeric setting.</summary>
public sealed class FaultOptions
{
    /// <summary>Drop every Nth outgoing message.</summary>
    public int DropEveryN { get; set; }
    /// <summary>Delay each send by this many milliseconds.</summary>
    public int DelayMilliseconds { get; set; }
    /// <summary>Duplicate every Nth outgoing message.</summary>
    public int DuplicateEveryN { get; set; }
    /// <summary>Disconnect after N sends.</summary>
    public int DisconnectAfterMessages { get; set; }
    /// <summary>Flip the first byte of the next payload.</summary>
    public bool CorruptNextPacket { get; set; }
}

/// <summary>
/// Wrap a transport to simulate dropped, delayed, duplicated or damaged packets.
/// </summary>
public sealed class FaultInjectingTransport : ITransport
{
    private readonly ITransport inner;
    private readonly FaultOptions options;
    private long sentCount;
    private bool disconnectFired;

    public FaultInjectingTransport(ITransport inner, FaultOptions options)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.options = options ?? new FaultOptions();
        inner.Connected += () => Connected?.Invoke();
        inner.DataReceived += data => DataReceived?.Invoke(data);
        // Clear state after stopping the underlying transport, even if disconnect arrives later.
        inner.Disconnected += () =>
        {
            if (disconnectFired) return;
            disconnectFired = true;
            Disconnected?.Invoke();
        };
    }

    public bool IsConnected => inner.IsConnected;
    public TransportCapabilities Capabilities => inner.Capabilities;
    public event Action? Connected;
    public event Action<ArraySegment<byte>>? DataReceived;
    public event Action? Disconnected;
    public long SentCount => Interlocked.Read(ref sentCount);

    public void Connect(string address, ushort port)
    {
        disconnectFired = false; sentCount = 0; // Rearm after reconnect.
        inner.Connect(address, port);
    }

    public void Send(ArraySegment<byte> payload, TransportChannel channel = TransportChannel.ReliableGameplay)
    {
        var n = Interlocked.Increment(ref sentCount);

        // Delay delivery.
        if (options.DelayMilliseconds > 0) Thread.Sleep(options.DelayMilliseconds);

        // Disconnect before sending.
        if (options.DisconnectAfterMessages > 0 && n >= options.DisconnectAfterMessages)
        {
            if (!disconnectFired)
            {
                disconnectFired = true;
                inner.Stop();
                Disconnected?.Invoke();
            }
            return;
        }

        // Simulate loss.
        if (options.DropEveryN > 0 && n % options.DropEveryN == 0) return;

        // Simulate corruption.
        var bytes = new byte[payload.Count];
        Array.Copy(payload.Array!, payload.Offset, bytes, 0, payload.Count);
        if (options.CorruptNextPacket)
        {
            options.CorruptNextPacket = false;
            if (bytes.Length > 0) bytes[0] ^= 0xFF;
        }
        inner.Send(new ArraySegment<byte>(bytes), channel);

        // Simulate a duplicate.
        if (options.DuplicateEveryN > 0 && n % options.DuplicateEveryN == 0)
            inner.Send(new ArraySegment<byte>(bytes), channel);
    }

    public void Tick(int processLimit = 100) => inner.Tick(processLimit);
    public void Stop() => inner.Stop();
    public void Dispose() => inner.Dispose();
}
