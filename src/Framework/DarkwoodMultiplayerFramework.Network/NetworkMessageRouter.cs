using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodMultiplayerFramework.Network;

/// <summary>
/// Route messages through registered handlers.
/// </summary>
public sealed class NetworkMessageRouter
{
    private readonly List<INetworkMessageHandler> handlers = new List<INetworkMessageHandler>();

    public void Register(INetworkMessageHandler handler) => handlers.Add(handler);

    /// <summary>Return false if no handler accepted the message.</summary>
    public bool Dispatch(PeerContext peer, ProtocolEnvelope envelope)
    {
        for (var i = 0; i < handlers.Count; i++)
        {
            if (handlers[i].Handles(envelope.MessageType))
            {
                handlers[i].Handle(peer, envelope);
                return true;
            }
        }
        return false;
    }
}
