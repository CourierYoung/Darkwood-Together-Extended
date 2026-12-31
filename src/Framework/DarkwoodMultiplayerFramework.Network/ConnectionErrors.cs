using DarkwoodMultiplayerFramework.Core;
using System;
using System.Net.Sockets;

namespace DarkwoodMultiplayerFramework.Network;

internal interface IConnectErrorSource
{
    string? ConnectError { get; }
}

/// <summary>Local failure categories. Protocol rejection codes stay unchanged on the wire.</summary>
public static class ConnectionErrors
{
    public static string SocketCode(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => "TCP_CONNECTION_REFUSED",
        SocketError.TimedOut => "TCP_CONNECT_TIMEOUT",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => "TCP_UNREACHABLE",
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "TCP_ADDRESS_UNKNOWN",
        SocketError.AddressAlreadyInUse => "TCP_PORT_IN_USE",
        SocketError.AccessDenied => "TCP_ACCESS_DENIED",
        _ => "TCP_CONNECT_FAILED"
    };

    // Only show a bounded code. A remote reject may include untrusted text, paths or markup.
    public static string Code(string? error)
    {
        if (string.IsNullOrEmpty(error)) return "UNKNOWN";
        int count = 0;
        foreach (var c in error!)
        {
            if (c == ' ' || c == ':' || c == '(') break;
            if (++count > 48 || !(c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '_')) return "UNKNOWN";
        }
        return count == 0 ? "UNKNOWN" : error!.Substring(0, count);
    }

    public static string Describe(string? error, int port) => Describe(error, port, true);

    public static string Describe(string? error, int port, bool english)
    {
        var code = Code(error);
        var message = code switch
        {
            "TCP_CONNECTION_REFUSED" => "Connection refused on TCP {0}. Check the address and ask the host to start listening.",
            "TCP_CONNECT_FAILED" or "TRANSPORT_CONNECT_FAILED" => "Cannot reach TCP {0}. Check the address, port and Radmin network.",
            "TCP_CONNECT_TIMEOUT" => "TCP {0} timed out. Check connectivity and the host firewall.",
            "TCP_UNREACHABLE" => "Host unreachable. Check the network and Radmin status.",
            "TCP_ADDRESS_UNKNOWN" => "Cannot resolve host. Enter the IP or hostname without a port.",
            "TCP_PORT_IN_USE" => "TCP {0} is in use. Free it or choose another port.",
            "TCP_ACCESS_DENIED" => "Access denied for TCP {0}. Check local restrictions.",
            "HOST_LISTEN_FAILED" => "Cannot listen on TCP {0}. Check the port and network settings.",
            "HOST_LISTENER_STOPPED" => "TCP listener stopped on {0}. Host again.",
            "HANDSHAKE_TIMEOUT" => "Handshake timed out. Check the DMF port and host responsiveness.",
            "HANDSHAKE_DISCONNECTED" => "Disconnected during handshake. Check the port and host log.",
            "INCOMPATIBLE_FRAMEWORK_VERSION" => "DMF protocols differ. Use the same installer.",
            "GAME_CONTENT_INCOMPLETE" => "Check Assembly-CSharp.dll and resources.assets. Install both Reoccurring Nightmare 1.1g files or restore both originals, then restart.",
            "INCOMPATIBLE_GAME_BUILD" => "Match Darkwood versions and use vanilla on both sides or Reoccurring Nightmare 1.1g on both.",
            "BUILD_MISMATCH" or "BUILD_SOURCE_FINGERPRINT_MISMATCH" or "BUILD_SOURCE_HASH_MISMATCH" => "DMF builds differ. Reinstall from the same package.",
            "BUILD_DIRTY" => "Modified development build detected. Use matching clean builds.",
            "SESSION_FULL" => "Session full. The player limit includes the host.",
            "INVALID_HANDSHAKE_PACKET" => "Invalid handshake. Check the port and DMF builds.",
            "TRANSPORT_DISCONNECTED" or "CLIENT_DISCONNECTED" => "Disconnected. Check the host and network.",
            "CLIENT_PROTOCOL_FAILED" or "TRANSPORT_TICK_FAILED" => "Network processing failed. Stop, check both installs and retry.",
            "HOST_HANDLER_FAILED" => "Host request failed. Check the host log.",
            "SAVE_LOAD_FAILED" => "Save load failed. Restart and join from the main menu.",
            "SAVE_LOAD_TIMEOUT" or "LOAD_TIMEOUT" => "Loading timed out. Check host progress and restart before joining.",
            "RESTART_REQUIRED" or "CLEAN_START_REQUIRED" => "Restart the game before joining to protect local saves.",
            "SCENE_MISMATCH" or "BINDING_SCENE_MISMATCH" => "Scenes differ. Wait for the host to finish loading and rejoin.",
            "REGISTRY_BUILD_FAILED" or "REGISTRY_REQUEST_FAILED" or "BINDING_COUNT_MISMATCH" or "ENTITY_BINDING_INCOMPLETE" or "RESYNC_REQUIRED" or "WORLD_FLOW_FAILED"
                => "World sync failed. Stop and rejoin after the host finishes loading.",
            _ => "Multiplayer error. Check the BepInEx log."
        };
        var text = MultiplayerText.Select(message, english);
        return string.Format(text, port) + " [" + code + "]";
    }
}
