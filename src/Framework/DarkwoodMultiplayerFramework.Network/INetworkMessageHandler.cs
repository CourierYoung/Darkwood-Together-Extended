using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.Network;

/// <summary>
/// Message origin.
/// </summary>
public readonly struct PeerContext
{
    /// <summary>Sender ID as seen by the receiver.</summary>
    public int PeerId { get; }
    /// <summary>True on the client when the host sent the message.</summary>
    public bool FromHost { get; }

    public PeerContext(int peerId, bool fromHost)
    {
        PeerId = peerId;
        FromHost = fromHost;
    }
}

/// <summary>
/// Register one handler per message domain with NetworkMessageRouter.
/// </summary>
public interface INetworkMessageHandler
{
    /// <summary>Check whether this handler accepts the message type.</summary>
    bool Handles(ProtocolMessageType type);
    /// <summary>Dispatch the message. The caller converts exceptions to protocol errors.</summary>
    void Handle(PeerContext peer, ProtocolEnvelope envelope);
}
