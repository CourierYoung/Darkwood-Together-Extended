// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodTogether;
using Steamworks;
using UnityEngine;
using Match = Steamworks.SteamMatchmaking;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

internal sealed class RoomInfo
{
    internal string Name = "";
    internal string Address = "";
    internal ushort Port = 17777;
    internal CSteamID Lobby;
    internal int Occupied, Capacity;
    internal bool Invitation;
    internal string Label => Name + (Capacity > 0 ? "    " + Occupied + "/" + Capacity : "");
}

public static class CoopRooms
{
    private sealed class Endpoints : ITransportFactory
    {
        public ITransport CreateClient(string path)
        {
            ITransport client = IsSteam ? (ITransport)new SteamRoomClient(owner) : new LanClientTransport();
            queues = (IQueues)client;
            return client;
        }
        public IServerTransport CreateServer(string path)
        {
            IServerTransport host = IsSteam ? (IServerTransport)new SteamRoomServer() : new LanServerTransport();
            queues = (IQueues)host;
            return host;
        }
    }

    private static DarkwoodAdapterRuntime Game => DarkwoodAdapterRuntime.Instance!;
    private static IDisposable? transport;
    private static IQueues? queues;
    private static Callback<GameLobbyJoinRequested_t>? invited;
    private static Callback<LobbyDataUpdate_t>? updated;
    private static CallResult<LobbyCreated_t>? creating;
    private static CallResult<LobbyEnter_t>? joining;
    private static CSteamID lobby, owner, target;
    private static ushort port;
    private static int capacity;
    private static bool trying;
    private static float timeout, nextCheck;
    private const string Product = "dw-together";
    private static readonly List<RoomInfo> found = new List<RoomInfo>();
    private static readonly HashSet<ulong> searching = new HashSet<ulong>();
    internal static IReadOnlyList<RoomInfo> Rooms => found;
    internal static event Action<RoomInfo>? Invitation;
    internal static int Revision { get; private set; }
    internal static string RoomName { get; private set; } = "";
    public static string Status { get; private set; } = "";
    public static bool Busy => trying || (Game && Game.IsClient && !Game.HandshakeComplete && Game.State != ConnectionState.Failed);
    public static bool Active => Game && Game.State != ConnectionState.Failed &&
        (Game.IsHost && Game.hostSession?.IsActive == true || Game.IsClient && Game.HandshakeComplete);
    internal static bool IsSteam { get; private set; }
    public static bool SteamAvailable { get; private set; }

    internal static void Init()
    {
        transport = TransportRegistry.Shared.Register(TransportRegistry.ApiVersion, new Endpoints());
        Discovery.BindAddress = IPAddress.Any;
    }
    internal static IBacklog? QueueFor(int id) => queues?.QueueFor(id);

    internal static string ResolveGuest(int peer, string? guestKey)
    {
        if (!CoopSaves.IsHost || !Guid.TryParseExact(guestKey, "N", out var device) || device == Guid.Empty) return "";
        // Only the accepted Steam connection can establish an account association.
        ulong steam = IsSteam ? (queues as SteamRoomServer)?.PeerId(peer) ?? 0 : 0;
        if (IsSteam && steam == 0) return "";
        try
        {
            return GuestAliases.Resolve(CoopSaves.WorldId, GameContent.Nightmare, device, steam);
        }
        catch (Exception error)
        {
            Fix.Warning("Reading guest connections", error);
            return "";
        }
    }

    internal static string LocalGuestKey()
    {
        ulong user = 0;
        if (UnityEngine.Object.FindObjectOfType<SteamManager>() && SteamManager.Initialized)
        {
            var id = SteamUser.GetSteamID();
            if (id.IsValid()) user = id.m_SteamID;
        }
        if (IsSteam && user == 0) throw new InvalidOperationException("Steam account is unavailable.");
        return GuestAliases.LocalDevice(user);
    }

    internal static bool Member(CSteamID user)
    {
        if (!lobby.IsValid() || !user.IsValid() || user == owner) return false;
        int count = Match.GetNumLobbyMembers(lobby);
        for (int n = 0; n < count; n++) if (Match.GetLobbyMemberByIndex(lobby, n) == user) return true;
        return false;
    }

    private static void UpdateSteam()
    {
        if (Time.realtimeSinceStartup < nextCheck) return;
        nextCheck = Time.realtimeSinceStartup + 3;
        SteamAvailable = false;
        if (!UnityEngine.Object.FindObjectOfType<SteamManager>() || !SteamManager.Initialized ||
            !SteamUser.BLoggedOn() || SteamUtils.GetAppID().m_AppId != 274520) return;
        SteamAvailable = true;
        if (invited != null) return;
        invited = Callback<GameLobbyJoinRequested_t>.Create(invite =>
        {
            if (Active || Busy || !Game || Game.CurrentScene != "Darkwood" || Player.Instance || CoopSaves.IsHost) return;
            var id = invite.m_steamIDLobby;
            if (!id.IsValid()) return;
            Invitation?.Invoke(new RoomInfo { Lobby = id, Invitation = true, Name = "Steam invitation" });
        });
        updated = Callback<LobbyDataUpdate_t>.Create(update =>
        {
            if (update.m_bSuccess != 0 && searching.Contains(update.m_ulSteamIDLobby)) IncludeSteam(new CSteamID(update.m_ulSteamIDLobby));
        });
        creating = CallResult<LobbyCreated_t>.Create(Created);
        joining = CallResult<LobbyEnter_t>.Create(Entered);
    }

    internal static string Clean(string? raw, int max = 24) =>
        new string((raw ?? "").Where(c => !char.IsControl(c) && c != '<' && c != '>' && c != '|').Take(max).ToArray()).Trim();
    private static void IncludeSteam(CSteamID id)
    {
        if (Match.GetLobbyData(id, Product) != Fix.NetVersion || found.Any(r => r.Lobby == id)) return;
        found.Add(new RoomInfo {
            Lobby = id, Name = Clean(Match.GetLobbyData(id, "name")), Occupied = Match.GetNumLobbyMembers(id),
            Capacity = Match.GetLobbyMemberLimit(id)
        });
        Revision++;
    }
    internal static void Refresh(bool steam)
    {
        found.Clear(); searching.Clear();
        Discovery.EndSearch(); Revision++;
        try
        {
            if (!steam)
            {
                Status = "Finding LAN rooms...";
                Discovery.Search();
                return;
            }
            if (!SteamAvailable) { Status = "Launch from Steam and stay online."; return; }
            Status = "Finding friend lobbies...";
            const EFriendFlags filter = EFriendFlags.k_EFriendFlagImmediate;
            int count = SteamFriends.GetFriendCount(filter);
            for (int i = 0; i < count; i++)
            {
                var id = SteamFriends.GetFriendByIndex(i, filter);
                if (!SteamFriends.GetFriendGamePlayed(id, out var info) || info.m_gameID.AppID() != SteamUtils.GetAppID()) continue;
                var room = info.m_steamIDLobby;
                if (!room.IsValid() || !searching.Add(room.m_SteamID)) continue;
                IncludeSteam(room);
                Match.RequestLobbyData(room);
            }
        }
        catch (Exception error)
        {
            Status = steam ? "Could not search for friends." : "LAN search failed. Connect by IP.";
            Fix.Warning("Find rooms", error);
        }
    }

    internal static void Host(bool steam, string name, int count, ushort listenPort)
    {
        if (trying || Active || !CoopSaves.IsHost) return;
        Close();
        IsSteam = steam;
        capacity = Math.Max(2, Math.Min(count, 8));
        RoomName = Clean(name); port = listenPort;
        Game.SetPlayerCount(capacity);
        if (!Game.ApplyNetworkConfiguration("127.0.0.1", port.ToString(), out var error)) { Status = error; return; }
        try
        {
            if (!steam) { StartServer(); return; }
            if (!SteamAvailable || creating == null) { Status = "Steam offline. LAN is available."; return; }
            SteamNetworkingUtils.InitRelayNetworkAccess();
            trying = true;
            timeout = Time.realtimeSinceStartup + 35;
            Status = "Creating a room...";
            creating.Set(Match.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, capacity));
        }
        catch (Exception e) { Abort(e); }
    }
    private static void Created(LobbyCreated_t info, bool failed)
    {
        if (!trying || failed || info.m_eResult != EResult.k_EResultOK)
        {
            trying = false; Status = "Steam lobby creation failed."; Revision++; return;
        }
        try
        {
            lobby = new CSteamID(info.m_ulSteamIDLobby);
            owner = SteamUser.GetSteamID();
            if (!Match.SetLobbyData(lobby, Product, Fix.NetVersion) || !Match.SetLobbyData(lobby, "name", RoomName))
                throw new InvalidOperationException("Could not publish room details.");
            StartServer();
        }
        catch (Exception e) { Abort(e); }
    }

    private static void StartServer()
    {
        trying = false;
        Game.StartHost();
        if (!Active) { Status = Game.SessionError; ReleaseRoom(); return; }
        Status = RoomName; Revision++;
        if (!IsSteam)
        {
            try { Discovery.Open(); }
            catch (SocketException e) { Fix.Warning("LAN discovery unavailable. Direct IP still works.", e); }
        }
    }

    internal static void Join(RoomInfo room)
    {
        if (trying || Active || CoopSaves.IsHost) return;
        Close();
        RoomName = Clean(room.Name);
        IsSteam = room.Lobby.IsValid();
        try
        {
            if (!Game.ApplyNetworkConfiguration(IsSteam ? "127.0.0.1" : room.Address, room.Port.ToString(), out var error))
            { Status = error; return; }
            if (!IsSteam) { Connect(); return; }
            if (!SteamAvailable || joining == null) { Status = "Start via Steam or select LAN."; return; }
            SteamNetworkingUtils.InitRelayNetworkAccess();
            trying = true; timeout = Time.realtimeSinceStartup + 35;
            Status = "Joining a room...";
            target = room.Lobby;
            joining.Set(Match.JoinLobby(target));
        }
        catch (Exception e) { Abort(e); }
    }

    private static void Entered(LobbyEnter_t info, bool failed)
    {
        trying = false;
        if (failed || info.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
        { Status = "STEAM_JOIN_FAILED"; Revision++; return; }
        try
        {
            lobby = new CSteamID(info.m_ulSteamIDLobby);
            owner = Match.GetLobbyOwner(lobby);
            if (lobby != target || !owner.IsValid() || owner == SteamUser.GetSteamID() || Match.GetLobbyData(lobby, Product) != Fix.NetVersion)
            { ReleaseRoom(); Status = "INCOMPATIBLE_FRAMEWORK_VERSION"; Revision++; return; }
            RoomName = Clean(Match.GetLobbyData(lobby, "name"));
            Connect();
        }
        catch (Exception e) { Abort(e); }
    }
    private static void Connect()
    {
        Game.ConnectClient();
        Status = Game.State == ConnectionState.Failed ? Game.SessionError : "Connecting to host";
        Revision++;
    }
    internal static void Invite()
    {
        if (!Active || !IsSteam || !Game.IsHost || !lobby.IsValid()) return;
        if (!SteamAvailable || !SteamUtils.IsOverlayEnabled()) { Status = "Steam overlay unavailable"; return; }
        SteamFriends.ActivateGameOverlayInviteDialog(lobby);
    }

    internal static void Tick()
    {
        try { UpdateSteam(); }
        catch (Exception e) { SteamAvailable = false; Fix.Warning("Steam status", e); }
        if (trying && Time.realtimeSinceStartup >= timeout) { Close(); Status = "TCP_CONNECT_TIMEOUT"; return; }
        if (Active && Game.IsClient) Status = RoomName;
        if (Game && Game.State == ConnectionState.Failed && !Game.CoopChangingChapter)
        {
            if (Fix.EndingActive && Game.SessionError == "TRANSPORT_DISCONNECTED")
            {
                // The host is already reading credits. Finish the local ending.
                Close();
                return;
            }
            Status = Game.SessionError;
            if (lobby.IsValid()) ReleaseRoom();
        }
        try { Discovery.Pump(); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            // Windows reports an ICMP port-unreachable when no listener is running.
            Discovery.EndSearch();
            Status = "";
            Revision++;
        }
        catch (SocketException e) { Discovery.EndSearch(); Fix.Warning("Room discovery", e); }
    }
    private static void ReleaseRoom()
    {
        trying = false;
        if (lobby.IsValid() && SteamAvailable)
        {
            try { Match.LeaveLobby(lobby); }
            catch (Exception e) { Fix.Warning("Leaving Steam lobby", e); }
        }
        lobby = owner = target = CSteamID.Nil;
        Discovery.Close();
        queues = null;
        Revision++;
    }
    internal static void Close()
    {
        creating?.Cancel(); joining?.Cancel();
        if (Game && (Game.hostSession != null || Game.clientSession != null)) Game.StopNetwork();
        ReleaseRoom();
        Status = "";
    }
    internal static void Shutdown()
    {
        Close();
        creating?.Dispose(); joining?.Dispose(); invited?.Dispose(); updated?.Dispose();
        transport?.Dispose(); transport = null;
    }
    private static void Abort(Exception error)
    {
        Fix.Warning("Room service", error);
        Close(); Status = "ROOM_START_FAILED";
    }

    internal static class Discovery
    {
        internal static IPAddress BindAddress = IPAddress.Any;
        private const ushort QueryPort = 17778;
        private static UdpClient? server, scanner;
        private static float until;
        private static readonly string Prefix = Product + "/" + Fix.NetVersion + "|";
        private static string request = "";

        internal static void Open()
        {
            server?.Close();
            server = new UdpClient(new IPEndPoint(BindAddress, QueryPort));
            server.Client.Blocking = false;
        }
        internal static void Search()
        {
            EndSearch();
            scanner = new UdpClient(new IPEndPoint(BindAddress, 0)) { EnableBroadcast = true };
            scanner.Client.Blocking = false;
            request = Prefix + Guid.NewGuid().ToString("N");
            byte[] query = Encoding.ASCII.GetBytes(request);
            scanner.Send(query, query.Length, new IPEndPoint(BindAddress.Equals(IPAddress.Loopback) ? IPAddress.Loopback : IPAddress.Broadcast, QueryPort));
            until = Time.realtimeSinceStartup + 3;
        }
        internal static void Pump()
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            for (int n = 0; n < 5 && server != null && server.Available > 0; n++)
            {
                var raw = server.Receive(ref remote);
                if (!Active || !Game.IsHost || raw.Length != Prefix.Length + 32) continue;
                var query = Encoding.ASCII.GetString(raw);
                if (!query.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(query.Substring(Prefix.Length), "N", out _)) continue;
                var data = Encoding.UTF8.GetBytes(query + "|" + port + "|" + (1 + Game.hostSession!.ReadyPeerCount) + "|" + capacity + "|" + RoomName);
                server.Send(data, data.Length, remote);
            }
            if (scanner == null) return;
            if (Time.realtimeSinceStartup > until) { EndSearch(); Status = ""; Revision++; return; }
            for (int n = 0; n < 8 && scanner.Available > 0; n++)
            {
                var bytes = scanner.Receive(ref remote);
                if (bytes.Length > 256 || remote.Port != QueryPort) continue;
                var fields = Encoding.UTF8.GetString(bytes).Split('|');
                string address = remote.Address.ToString();
                if (fields.Length != 6 || fields[0] + "|" + fields[1] != request || !ushort.TryParse(fields[2], out var number) ||
                    number == 0 || !int.TryParse(fields[3], out int used) || !int.TryParse(fields[4], out int limit) ||
                    used < 1 || limit < used || limit > 8 || found.Count >= 20 || found.Any(r => r.Address == address && r.Port == number)) continue;
                found.Add(new RoomInfo { Address = address, Port = number, Occupied = used, Capacity = limit, Name = Clean(fields[5]) });
                Revision++;
            }
        }
        internal static void EndSearch() { scanner?.Close(); scanner = null; }
        internal static void Close() { EndSearch(); server?.Close(); server = null; }
    }
}

public sealed partial class DarkwoodAdapterRuntime
{
    internal bool CoopChangingChapter => returnChapter.Length != 0 || waitingChapter.Length != 0;
}
