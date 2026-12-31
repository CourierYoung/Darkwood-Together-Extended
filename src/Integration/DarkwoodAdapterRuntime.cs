using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using DarkwoodMultiplayerFramework.Actions;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Entities;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.Protocol;
using DarkwoodMultiplayerFramework.DarkwoodAdapter.World;
#if !TOGETHER
using DarkwoodMultiplayerFramework.DarkwoodAdapter.Testing;
#endif
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;


namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;


/// <summary>Darkwood-specific boundary. It owns scene/player discovery while protocol logic stays in src modules.</summary>
public sealed partial class DarkwoodAdapterRuntime : MonoBehaviour, IMultiplayerRuntimeHost
{
    // Runtime services exposed to domain handlers.
    IReadOnlyCollection<int> IMultiplayerRuntimeHost.ReadyPeers => readyPeers;
    /// <summary>Expose ready peers to host commit handlers.</summary>
    public int[] ReadyPeersSnapshot { get { lock (readyPeers) return readyPeers.ToArray(); } }
    // The host executes an action, then broadcasts its effects for replay.
    public Actions.ActionSyncManager? Actions { get; private set; }
    private bool quitting;
    public bool IsQuitting => quitting;
    private void OnApplicationQuit() { quitting = true; }
    long IMultiplayerRuntimeHost.ServerTick => serverTick;
    DarkwoodEntityReplication IMultiplayerRuntimeHost.Replication => replication;
    DarkwoodPlayerService IMultiplayerRuntimeHost.Players => Players;
    int IMultiplayerRuntimeHost.LocalPeerId => Session.LocalPeerId;
    void IMultiplayerRuntimeHost.BroadcastInventory(InventoryStateMessage inventory) => BroadcastInventory(inventory);
    void IMultiplayerRuntimeHost.Queue(int peer, ProtocolMessageType type, byte[] payload) => Queue(peer, type, payload);
    void IMultiplayerRuntimeHost.SendToHost(ProtocolMessageType type, byte[] payload) { if (clientSession != null) clientSession.Send(type, payload); }
    void IMultiplayerRuntimeHost.ScheduleStop(float delay) => ScheduleStop(delay);
    void IMultiplayerRuntimeHost.LogInfo(string message) => log?.LogInfo(message);
    void IMultiplayerRuntimeHost.LogWarning(string message) => log?.LogWarning(message);
    // Authoritative cursor access for world and entity operations.
    void IMultiplayerRuntimeHost.SetHeldItem(int peer, HeldItemStatePayload? held) { if (held is null) HeldItems.Remove(peer); else HeldItems[peer] = held.Value; }
    bool IMultiplayerRuntimeHost.TryGetHeldItem(int peer, out HeldItemStatePayload held) => HeldItems.TryGetValue(peer, out held);
    public static DarkwoodAdapterRuntime? Instance { get; private set; }
    public bool ClientSaveLoadPending { get => SaveState.ClientSaveLoadPending; set => SaveState.ClientSaveLoadPending = value; }
    public static void LogMessage(string message) => Instance?.log?.LogInfo(message);
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    // Track whether this connection loaded a fresh world from its downloaded save.
    private bool clientWorldFreshForSession;
    // Distinguish a clean solo scene from a multiplayer world left in this process.
    private bool everLoadedDmfWorld;
    public string StateDisplay => StateText(State);
    public string CurrentScene => SceneManager.GetActiveScene().name;
    public Player? LocalPlayer => Player.Instance;
    public int RegistryCount => registry?.Count ?? 0;
    public string RegistryDigest { get; private set; } = string.Empty;
    public bool IsHost => Session.IsHost;
    public bool IsClient => Session.IsClient;
    public bool HandshakeComplete => clientSession != null && clientSession.HandshakeComplete;
    public string LastNetworkError => clientSession?.LastError ?? string.Empty;
    public string ActiveClientSaveDirectory { get; private set; } = string.Empty;
    /// <summary>Keep local saves protected after joining as a guest.
    /// Restart before saving locally to avoid mixing state across profiles.</summary>
    public bool SaveGuardActive { get; private set; }
    public string ConfiguredAddress => addressConfig?.Value ?? "127.0.0.1";
    public int ConfiguredPort => portConfig?.Value ?? 17777;
    public int ConfiguredPlayerCount => playerCountConfig?.Value ?? 2;
    public int ReadyPeerCount => readyPeers.Count;
    public int LocalPeerId => clientSession?.PeerId ?? (IsHost ? 0 : -1);
    public long AcceptedActionCount => acceptedActions;
    public long RejectedActionCount => rejectedActions;
    public long DuplicateActionCount => duplicateActions;
    public bool ApplyingAuthoritativeInventory => replication.ApplyingRemote;
    public string SessionError => Session.Error.Length > 0 ? Session.Error : LastNetworkError;
    public int SessionPort { get; private set; }
    public string SessionAddress { get; private set; } = string.Empty;
    public bool CanRetryJoin => State == ConnectionState.Failed && clientSession != null && clientSession.PeerId < 0;
    public string TransferProgress => SaveState.TransferProgressValue; // Read-only service state.
    public bool IsMultiplayerActive => hostSession?.IsActive == true || clientSession?.HandshakeComplete == true;
    public bool AllDowned => DarkwoodDownedPatch.AllDowned;
    public RescueProgressMessage LastRescueProgress => Combat?.LastRescueProgress ?? default;
    public bool TryGetKnownPlayerPosition(int playerId, out Vector3 position)
    {
        var myId = IsHost ? 0 : (clientSession?.PeerId ?? -1);
        if (playerId == myId) { var player = Player.Instance; if (player != null) { position = player.transform.position; return true; } position = Vector3.zero; return false; }
        if (IsHost && Players.TryGetRemotePosition(playerId, out position)) return true;
        if (Players.RemotePlayers.TryGetPosition(playerId, out position)) return true;
        position = Vector3.zero;
        return false;
    }

    internal readonly DarkwoodEntityScanner scanner = new DarkwoodEntityScanner();
    /// <summary>Current role, connection state, identity and scene.</summary>
    public SessionContext Session { get; } = new SessionContext();
    /// <summary>Lifecycle of objects spawned during play.</summary>
    internal DarkwoodRuntimeEntityService RuntimeEntities { get; private set; } = null!;
    /// <summary>Combat, health, downed state and rescue.</summary>
    internal DarkwoodCombatService Combat { get; private set; } = null!;
    /// <summary>Remote poses, mirrored inventories and guest profiles.</summary>
    public DarkwoodPlayerService Players { get; private set; } = null!;
    /// <summary>Replication counters reported every five seconds.</summary>
    public SyncHealthStats SyncHealth { get; private set; } = null!;
#if !TOGETHER
    /// <summary>Per-process test agent.</summary>
    public DualInstanceTestAgent? TestAgent { get; set; }
    /// <summary>Coordinates multiplayer test phases.</summary>
    public DualInstanceTestCoordinator? TestCoordinator { get; set; }
#endif
    // Track remote cursors here. The host uses the native cursor.
    public readonly Dictionary<int, HeldItemStatePayload> HeldItems = new Dictionary<int, HeldItemStatePayload>();
    // Copy the source stack before requesting a grab so replay can still access it.
    private readonly Dictionary<Guid, InvItemClass> pendingGrabSnapshots = new Dictionary<Guid, InvItemClass>();
    // Scope native replay to host-approved actions without echoing updates.
    private int replayScopeDepth;
    public bool ReplayingAuthoritativeAction => replayScopeDepth > 0;
    public AuthorityReplayScopeHandle BeginAuthorityReplay()
    {
        replayScopeDepth++;
        replication.BeginRemoteApply();
        return new AuthorityReplayScopeHandle(this);
    }
    public sealed class AuthorityReplayScopeHandle : IDisposable
    {
        private readonly DarkwoodAdapterRuntime runtime;
        public AuthorityReplayScopeHandle(DarkwoodAdapterRuntime runtime) { this.runtime = runtime; }
        public void Dispose()
        {
            if (runtime.replayScopeDepth > 0) runtime.replayScopeDepth--;
            if (runtime.replayScopeDepth <= 0) { runtime.replayScopeDepth = 0; runtime.replication.EndRemoteApply(); }
        }
    }
    /// <summary>Save and snapshot transfer state.</summary>
    internal DarkwoodSaveTransferService SaveState { get; private set; } = null!;
    internal DarkwoodWorldAuthorityService World { get; private set; } = null!;
    internal EntityRegistry<Component>? registry;
    internal ManualLogSource? log;
    private string lastScene = string.Empty;
    private bool registryDirty = true;
    private readonly HashSet<string> scaledHostInventoryKeys = new HashSet<string>(StringComparer.Ordinal);
    private bool hostLootScaleScanComplete;
    private bool hostLootScaleScanStarted;
    private Coroutine? hostLootScaleCoroutine;
    private string lootScaleLedgerPath = string.Empty;
    internal HostHandshakeSession? hostSession;
    internal ClientHandshakeSession? clientSession;
    private string telepathyPath = string.Empty;
    /// <summary>Telepathy assembly used by the loopback client.</summary>
    public string TelepathyPath => telepathyPath;
    private bool f1WasDown;
    private bool f2WasDown;
    private bool f3WasDown;
    internal readonly DarkwoodEntityReplication replication = new DarkwoodEntityReplication();
    /// <summary>Look up the entity ID for container conflict recovery.</summary>
    public bool TryGetEntityId(Component component,out EntityId id)=>replication.TryGetId(component,out id);

    private readonly Dictionary<int, Queue<OutgoingPacket>> outgoing = new Dictionary<int, Queue<OutgoingPacket>>();
    internal readonly HashSet<int> readyPeers = new HashSet<int>();

    internal long serverTick;

    private float nextDelta;
    private float nextInventoryDelta;


    private float nextPose;
    private uint poseSequence;
    private string sessionError = string.Empty;
    private readonly ActionIdempotencyCache actionCache = new ActionIdempotencyCache();
    // The protocol response is cached alongside the abstract result so a retry can
    // be answered byte-for-byte without applying the game mutation a second time.
    private readonly Dictionary<Guid,ActionResultMessage> cachedActionResults = new Dictionary<Guid,ActionResultMessage>();
    private readonly Dictionary<Guid,ActionRejectedMessage> cachedActionRejections = new Dictionary<Guid,ActionRejectedMessage>();
    private readonly Dictionary<Guid,int> cachedActionOwners = new Dictionary<Guid,int>();
    private readonly Dictionary<Guid,ActionRequestMessage> pendingActions = new Dictionary<Guid,ActionRequestMessage>();

#if !TOGETHER
    /// <summary>Enable automatic loopback testing.</summary>
    public bool AutoSelfTest => autoSelfTestConfig?.Value ?? false;
#endif
    private float nextProfileAutosave;
    private const float ProfileAutosaveSeconds = 30f;
    private float scheduledStopAt;
    private float nextRegistryAudit;
    private float nextLoadDiag;
    private float nextSyncDiag;
    private float nextGhostScan;
    private float nextRegistryRebuildWarnAt;
    /// <summary>A new host registry generation invalidates all previous client bindings.</summary>
    private int registryGeneration;
    /// <summary>Descriptors for the host binding manifest.</summary>
    private Coroutine? hostRegistryStabilizer;
    /// <summary>Indicates whether the host registry is stable.</summary>
    private bool hostRegistryStable;
    /// <summary>Set once the local candidate scan has stabilized.</summary>
    private bool clientCandidatesReady;
    private int clientCandidatesCount;
    private string clientCandidateDigest = string.Empty;
    private int lastBindingGeneration = -1;
    private long acceptedActions;
    private long rejectedActions;
    private long duplicateActions;

    /// <summary>IDs missing from the guest's local bindings.
    /// Ignore their inventory and state updates until the corresponding objects spawn.</summary>
    private readonly HashSet<EntityId> missingEntities = new HashSet<EntityId>();
    private const float AttackCooldownSeconds = 0.35f;


    private sealed class OutgoingPacket
    {
        public ProtocolMessageType Type;
        public byte[] Payload = Array.Empty<byte>();
        public string TransferLabel = string.Empty;
        public int ChunkIndex = -1;
        public int ChunkCount;
        public bool IsBulk => ChunkIndex >= 0 && ChunkCount > 0;
    }

    // Include the build identity in the handshake.
    private ProtocolIdentity Identity => new ProtocolIdentity(
#if TOGETHER
        DarkwoodTogether.Fix.NetVersion,
#else
        ProtocolVersions.Framework,
#endif
        GameContent.Version,
        DarkwoodMultiplayerFramework.Core.BuildIdentity.GitCommit,
        DarkwoodMultiplayerFramework.Core.BuildIdentity.SourceFingerprint,
        DarkwoodMultiplayerFramework.Core.BuildIdentity.GitDirty,
        DarkwoodMultiplayerFramework.Core.BuildIdentity.SourceHash);



    public void StartHost()
    {
        if (!GameContent.Valid)
        {
            Session.Error = sessionError = "GAME_CONTENT_INCOMPLETE";
            SetState(ConnectionState.Failed);
            log?.LogError(ConnectionErrors.Describe(sessionError, SessionPort));
            return;
        }
        // Prevent a stale guest world from overwriting a local save.
        if (everLoadedDmfWorld || SaveGuardActive)
        {
            Session.Error = "RESTART_REQUIRED";
            log?.LogError("Restart Darkwood before hosting. Local saves are protected after joining another player's game.");
            SetState(ConnectionState.Failed);
            return;
        }
        StopNetwork();
        SessionPort = Port;
        try
        {
            hostSession = new HostHandshakeSession(TransportRegistry.Shared.CreateServer(telepathyPath), Identity);
            hostSession.PeerAccepted += OnPeerAccepted;
            hostSession.PeerRejected += OnPeerRejected;
            hostSession.PeerDisconnected += OnPeerDisconnected;
            hostSession.MessageReceived += OnHostMessage;
            hostSession.MaxPeers = Math.Max(0, ConfiguredPlayerCount - 1);
#if !TOGETHER
            Lobby = new RoomLobby(hostSession.MaxPeers + 1, ConfiguredPlayerName);
#endif
            hostSession.Start((ushort)SessionPort);
        }
        catch (Exception error) { FailHostListener(error); return; }
        Session.Role = MultiplayerRole.Host;
        Session.SessionId = Guid.NewGuid();
        Session.LocalPeerId = 0;
        Session.Scene = CurrentScene;
        Session.Error = string.Empty;
        SetState(ConnectionState.Connecting);
        log?.LogInfo($"Starting TCP listener on port {SessionPort}.");
    }

    private void TickHostListener()
    {
        if (hostSession == null) return;
        if (!Session.IsMultiplayerActive)
        {
            // Confirm the socket before reporting Ready or dispatching a guest's first packet.
            hostSession.Tick(0);
            if (!hostSession.IsActive) return;
            Session.IsMultiplayerActive = true;
            log?.LogInfo($"Host listening on TCP port {SessionPort} (guest limit {hostSession.MaxPeers}, party size {ConfiguredPlayerCount}).");
            hostRegistryStable = false;
        }
        hostSession.Tick();
#if TOGETHER
        // The prologue has its own ready gate. It can begin at the title screen.
        if (HostWorldLoaded && !hostRegistryStable && hostRegistryStabilizer == null)
            hostRegistryStabilizer = StartCoroutine(StabilizeHostRegistry());
#else
        TickLobby();
#endif
    }

    private void FailHostListener(Exception error)
    {
        var code = Session.IsMultiplayerActive ? "HOST_LISTENER_STOPPED" : "HOST_LISTEN_FAILED";
        if (error.GetBaseException() is System.Net.Sockets.SocketException socket)
        {
            var socketCode = ConnectionErrors.SocketCode(socket.SocketErrorCode);
            if (socketCode == "TCP_PORT_IN_USE" || socketCode == "TCP_ACCESS_DENIED") code = socketCode;
        }
        var port = SessionPort;
        StopNetwork();
        SessionPort = port;
        Session.Error = sessionError = code;
        SetState(ConnectionState.Failed);
        log?.LogError(ConnectionErrors.Describe(code, port) + " " + error);
    }

    public void ConnectClient()
    {
        if (!GameContent.Valid)
        {
            Session.Error = sessionError = "GAME_CONTENT_INCOMPLETE";
            SetState(ConnectionState.Failed);
            log?.LogError(ConnectionErrors.Describe(sessionError, SessionPort));
            return;
        }
        if (clientSession != null && (clientSession.Session.Lifecycle.State == ConnectionState.SaveTransfer
            || clientSession.Session.Lifecycle.State == ConnectionState.LoadingSave
            || clientSession.Session.Lifecycle.State == ConnectionState.BuildingRegistry
            || clientSession.Session.Lifecycle.State == ConnectionState.ApplyingSnapshot))
        {
            // Do not start another connection while a scene load is in progress.
            log?.LogWarning("Already loading the host save or waiting for a snapshot. Ignoring duplicate connection request.");
            return;
        }
        StopNetwork();
        // Protect local saves as soon as a guest connection starts. Keep the guard until restart.
        if (!SaveGuardActive) { SaveGuardActive = true; log?.LogInfo("[SAVE-GUARD] Local saves are protected until the game restarts."); }
        SessionPort = Port;
        SessionAddress = ConfiguredAddress.Trim();
        try
        {
            clientSession = new ClientHandshakeSession(TransportRegistry.Shared.CreateClient(telepathyPath), Identity);
            clientSession.HandshakeSucceeded += OnHandshakeSucceeded;
            clientSession.HandshakeFailed += OnHandshakeFailed;
            clientSession.MessageReceived += OnClientMessage;
#if TOGETHER
            CoopSaves.PrepareGuest();
            clientSession.GuestKey = CoopSaves.GuestKey;
#else
            clientSession.GuestKey = DarkwoodPlayerService.NormalizeGuestKey(playerNameConfig?.Value);
#endif
            Session.Role = MultiplayerRole.Client;
            Session.LocalPeerId = -1;
            Session.Error = string.Empty;
            log?.LogInfo($"Connecting to {SessionAddress}:{SessionPort}.");
            clientSession.Connect(SessionAddress, (ushort)SessionPort);
            SetState(clientSession.Session.Lifecycle.State);
        }
        catch (Exception error) { FailClient("TRANSPORT_CONNECT_FAILED", error); }
    }

    public bool ApplyNetworkConfiguration(string address, string portText, out string error)
    {
        error = string.Empty;
        address = (address ?? string.Empty).Trim();
        if (address.Length == 0) { error = "Enter the host address."; return false; }
        if (Uri.CheckHostName(address) == UriHostNameType.Unknown)
        { error = "Enter a valid IP address or hostname. Enter the port separately."; return false; }
        if (!int.TryParse((portText ?? string.Empty).Trim(), out var port) || port < 1 || port > 65535)
        { error = "Enter a TCP port from 1 to 65535."; return false; }
        if (addressConfig == null || portConfig == null) { error = "Multiplayer settings are not ready. Try again shortly."; return false; }
        addressConfig.Value = address;
        portConfig.Value = port;
        addressConfig.ConfigFile.Save();
        log?.LogInfo($"Saved network settings for {address}:{port}.");
        return true;
    }

    public void SetPlayerCount(int players)
    {
        if(playerCountConfig==null)return;
        playerCountConfig.Value=Mathf.Clamp(players,2,8);
        playerCountConfig.ConfigFile.Save();
        log?.LogInfo($"Room capacity set to {playerCountConfig.Value}.");
    }

    public void StopNetwork()
    {
        Lobby = null;
        lobbyDirty = false;
        clientWorldFreshForSession=false;
        ResetWorldFlow();
        if (hostRegistryStabilizer != null) { StopCoroutine(hostRegistryStabilizer); hostRegistryStabilizer = null; }
        pendingSavePeers.Clear();
        if (hostSession != null) foreach (var peer in readyPeers.ToArray()) Players.PersistGuestProfile(peer);
        if (clientSession != null) SaveIsolationCoordinator.EndSession("closed");
        if (clientSession != null) { clientSession.Dispose(); clientSession = null; }
        if (hostSession != null) { hostSession.Dispose(); hostSession = null; }
        if(hostLootScaleCoroutine!=null){StopCoroutine(hostLootScaleCoroutine);hostLootScaleCoroutine=null;}
        ClearJoins(false);
        clientContainerRevisions.Clear();
        commitHandlers?.ReleasePeer(null);
        AppliedInventoryRevisions.Clear();
        lastLocalInventoryRevision.Clear();
        inventoryDirty = false;
        containerDirty.Clear();
        reportedRemoval.Clear();
        pendingLocalDropByToken.Clear();
        pendingLocalDropType.Clear(); pendingLocalDropAmount.Clear(); pendingLocalDropPos.Clear();
        pendingDropCaptures.Clear(); ClearPendingLocalDrop();
        RuntimeEntities?.Reset();
        outgoing.Clear(); readyPeers.Clear(); pendingActions.Clear(); resyncedDropRequests.Clear();Players.Reset();SaveState.Reset();actionCache.Clear();cachedActionResults.Clear();cachedActionRejections.Clear();cachedActionOwners.Clear();missingEntities.Clear(); nextInventoryDelta=0f; nextProfileAutosave=0f; hostLootScaleScanComplete=false; hostLootScaleScanStarted=false;
        if (quitting)
        {
            var count = replication.DiscardSimulationOnQuit();
            log?.LogInfo($"[PROXY] application quit, released={count}");
        }
        else replication.RestoreSimulation();
        replication.ResetDeltaDiagnostics(); clientCandidatesReady=false; clientCandidatesCount=0; clientCandidateDigest=string.Empty; lastBindingGeneration=-1; bindingAssembler=null;  ActiveClientSaveDirectory=string.Empty; sessionError=string.Empty; scheduledStopAt=0f; clientSaveLoadKicked=false; Combat?.Reset();
 Session.Reset();
 SessionPort = 0;
 SessionAddress = string.Empty;
 SetState(ConnectionState.Disconnected);
 }

 public void Awake()
 {
 if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
        SaveIsolationCoordinator.RecoverIncompleteSessions();
        RuntimeEntities = new DarkwoodRuntimeEntityService(this); // Initialize the owning service.
        Combat = new DarkwoodCombatService(this); // Initialize the owning service.
        Players = new DarkwoodPlayerService(this, new DarkwoodRemotePlayers()); // Initialize the owning service.
        SaveState = new DarkwoodSaveTransferService(this);
        SyncHealth = new SyncHealthStats(this); // v0.9.2 P0-SYNC-HEALTH
        Actions = new Actions.ActionSyncManager(); // v0.9.0 Action Sync
        DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions.WorldActions.RegisterAll(Actions);
        World = new DarkwoodWorldAuthorityService(this, RuntimeEntities);
        Players.RemotePlayers.Logger = message => log?.LogInfo(message);
        lastScene = CurrentScene;
        RegisterMessageHandlers(); // Register message handlers.
        SceneManager.sceneLoaded += OnSceneLoaded;
        // Register specialized state adapters before general ones.
        replication.Adapters.Register(new World.CharacterStateAdapter());
        replication.Adapters.Register(new World.BearTrapStateAdapter());
        replication.Adapters.Register(new World.DoorStateAdapter());
        replication.Adapters.Register(new World.WindowStateAdapter());
        replication.Adapters.Register(new World.GenericItemStateAdapter());
        replication.Adapters.Register(new World.GeneratorStateAdapter());
        replication.Adapters.Register(new World.LightStateAdapter());
        // Resolve components on the owner even when the primary object is a different type.
        replication.Adapters.RegisterComponentType(WorldStateSchemas.Generator, typeof(Generator));
        replication.Adapters.RegisterComponentType(WorldStateSchemas.Light, typeof(ItemLight));
    }

    /// <summary>Defer shutdown until the combat service finishes the all-downed sequence.</summary>
    internal void ScheduleStop(float delay) => scheduledStopAt = Time.unscaledTime + delay;

    private void LateUpdate()
    {
        if (!quitting && DarkwoodDownedPatch.LocalDowned) DarkwoodDownedPatch.KeepStill();
    }

    public void Update()
    {
        if (quitting) return; // Stop scheduling updates during shutdown.
#if !TOGETHER
        PollHotkeys();
#endif
        try { TickHostListener(); }
        catch (Exception error)
        {
            if (hostSession?.IsActive != true) FailHostListener(error);
            else log?.LogError("Host failed to process a message: " + error);
            return;
        }
        try { clientSession?.Tick(); }
        catch (Exception error) { FailClient("TRANSPORT_TICK_FAILED",error); }
        try
        {
            if (TickChapterChange()) return;
            TickWorldFlow();
        }
        catch (Exception error)
        {
            if (IsHost) log?.LogError("[FLOW] " + error.Message);
            else FailClient("WORLD_FLOW_FAILED", error);
            return;
        }
        try {
        Players.RemotePlayers.Tick();
        TickPendingLocalDrop(); // Expire temporary local drops.
        TickPendingDropCaptureRetry(); // Retry incomplete drop capture for up to one second.
        TickRemovalReporter(); // Report persistent objects destroyed locally.
        TickTrapWatch();       // Poll for local trap activation as a fallback.
        TickStoryHeartbeat();  // Send clock and weather changes immediately and refresh every five seconds.
        TickDirtyReport();      // Batch local inventory and container updates.
        SyncHealth.Tick();      // Report synchronization counters every five seconds.
#if !TOGETHER
        TestAgent?.TickBootstrap(); // Advance the test agent.
#endif
        var scene = CurrentScene;
        if (!string.Equals(scene, lastScene, StringComparison.Ordinal)) MarkSceneChanged(scene);

        SetState(DetectState());
        // Only the stability scan can publish a host registry.
        if (registryDirty && Session.IsHost && readyPeers.Count > 0 && Time.unscaledTime >= nextRegistryRebuildWarnAt)
        {
            // Once ready, notify clients before replacing the registry.
            nextRegistryRebuildWarnAt = Time.unscaledTime + 10f;
            log?.LogWarning("A registry rebuild requires a scene change or all clients to disconnect.");
        }
        // Run separate host and client update loops.
        Combat.PollRescueHotkey();
        if (Session.IsHost && !InLobby) TickHost();
        else if (Session.IsClient && !InLobby) TickClient();
        if(scheduledStopAt>0f&&Time.unscaledTime>=scheduledStopAt){scheduledStopAt=0f;StopNetwork();}
        Combat.TickClient(); } finally { PumpOutgoing(); }
    }

    internal DarkwoodMultiplayerFramework.Protocol.InventoryStateMessage CaptureAuthoritativeInventoryForHost(DarkwoodMultiplayerFramework.Core.EntityId id) => replication.CaptureAuthoritativeInventory(id);

    /// <summary>Scan the scene once per second until the component set stabilizes.
        /// Use the same final scan for registration and replication.</summary>
    internal static bool HostWorldLoaded => Player.Instance != null && !global::Core.loadingGame
        && Singleton<WorldGenerator>.Instance != null && Singleton<WorldGenerator>.Instance.finished;

    private IEnumerator StabilizeHostRegistry()
    {
        yield return new WaitForSecondsRealtime(2f);
        if (hostSession == null) yield break;
        var deadline = Time.realtimeSinceStartup + 150f;
        var previousFingerprint = string.Empty;
        var stableChecks = 0;
        var lastScanned = Array.Empty<Component>();
        while (Time.realtimeSinceStartup < deadline)
        {
            if (hostSession == null) yield break;
            if (!HostWorldLoaded)
            {
                stableChecks = 0;
                previousFingerprint = string.Empty;
                yield return new WaitForSecondsRealtime(0.5f);
                continue;
            }
            lastScanned = scanner.ScanScene().ToArray();
            var fingerprint = ScanFingerprint(lastScanned);
            if (fingerprint == previousFingerprint) { stableChecks++; if (stableChecks >= 3) break; }
            else { stableChecks = 0; previousFingerprint = fingerprint; }
            yield return new WaitForSecondsRealtime(1f);
        }
        if (hostSession == null) yield break;
        if (stableChecks < 3 || lastScanned.Length == 0 || !HostWorldLoaded)
        {
            log?.LogWarning("[WORLD-GATE] Waiting for the host world to finish loading and stabilize.");
            hostRegistryStabilizer = StartCoroutine(StabilizeHostRegistry());
            yield break;
        }
        CommitAuthoritativeRegistry(lastScanned);
        hostRegistryStable = true;
        foreach (var peer in pendingSavePeers.Keys.ToArray())
        {
            pendingSavePeers.Remove(peer);
            try { PrepareSave(peer); }
            catch (Exception error) { AbortJoin(peer, error.Message); }
        }
        log?.LogInfo($"Committed host registry generation {registryGeneration} with {registry.Count} entities, fingerprint {previousFingerprint}, scene {CurrentScene}.");
        // Resume delayed join requests with the manifest followed by the snapshot.
        foreach (var request in SaveState.DrainPendingSnapshotRequests())
            if (hostSession != null) PrepareSnapshot(request.Key, request.Value);
    }

    private static string ScanFingerprint(Component[] components)
    {
        var identities = new List<EntityScanFingerprint.ScanIdentity>(components.Length);
        foreach (var c in components) identities.Add(new EntityScanFingerprint.ScanIdentity(c.GetType().Name, c.transform.GetInstanceID()));
        return EntityScanFingerprint.Compute(identities);
    }

    private float nextWorldAudit;
    /// <summary>List component types attached to registered world objects
    /// that still lack a typed state adapter.
    /// Exclude rendering, physics, audio and independently synchronized inventories.</summary>
    private static readonly HashSet<string> AuditedCoreTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Renderer","SpriteRenderer","Transform","RectTransform","CanvasRenderer","MeshRenderer","SkinnedMeshRenderer",
        "AudioSource","AudioListener","ParticleSystem","Light","Camera","Collider","Collider2D",
        "BoxCollider","BoxCollider2D","CircleCollider2D","PolygonCollider2D","CapsuleCollider2D","SphereCollider",
        "Rigidbody","Rigidbody2D","tk2dSprite","tk2dSpriteAnimator","Animator","Animation","TrailRenderer","LineRenderer",
    };
    /// <summary>Check for unbound drops and loot containers on clients.
    /// Remove stale local copies after the world becomes ready,
    /// but keep native drops awaiting a matching spawn.</summary>
    private void ScanGhostDroppedItems()
    {
        if (clientSession?.Session.Lifecycle.State != ConnectionState.Ready) return;
        var pending = new System.Collections.Generic.HashSet<Inventory>();
        foreach (var pv in pendingLocalDropByToken.Values) if (pv != null && pv.gameObject != null) pending.Add(pv);
        if (PendingLocalDropInventory != null && PendingLocalDropInventory.gameObject != null) pending.Add(PendingLocalDropInventory);
        var ghosts = new System.Collections.Generic.List<Inventory>();
        foreach (var inv in UnityEngine.Object.FindObjectsOfType<Inventory>())
        {
            if (inv == null) continue;
            if (inv.invType != Inventory.InvType.itemInv && inv.invType != Inventory.InvType.deathDrop) continue;
#if TOGETHER
            // A death bag or an actor can be local or waiting for an owner
            // binding. Only loose world pickups are eligible for this cleanup.
            var pickup = inv.GetComponent<Item>();
            if (inv.invType != Inventory.InvType.itemInv || pickup == null || !pickup.isDroppedItem ||
                inv.GetComponentInParent<Character>() != null || inv.GetComponent<DeathDrop>() != null) continue;
#endif
            if (RuntimeEntities.IsKnownDroppedMirror(inv)) continue;
            if (replication.TryGetId(inv, out _)) continue;
            if (pending.Contains(inv)) continue;
            // An NPC's own inventory may be waiting for its separate network ID.
            // Deleting it would also break the NPC's vanilla loot references.
            if (inv.invType == Inventory.InvType.deathDrop && inv.GetComponentInParent<NPC>() is NPC npc &&
                (npc.deathInventory == inv || npc.deathInventoryChapter2 == inv)) continue;
            ghosts.Add(inv);
        }
        if (ghosts.Count == 0) return;
        var it = ghosts[0].slots != null && ghosts[0].slots.Count > 0 ? ghosts[0].slots[0].invItem : null;
        log?.LogWarning($"[RUNTIME-GHOST] Removing {ghosts.Count} unregistered local drops. First: {ghosts[0].name} at {(it != null ? it.type : "?")}");
        var destroyed = 0;
        foreach (var inv in ghosts)
        {
            if (destroyed >= 8 || inv == null || inv.gameObject == null) break;
            try { UnityEngine.Object.Destroy(inv.gameObject); destroyed++; } catch (Exception) { }
        }
    }

    private void RunWorldAudit()
    {
        if (registry == null || registry.Count == 0) return;
        int ch = 0, dr = 0, wn = 0, it = 0, inv = 0;
        var unreplicated = new Dictionary<string, (int Count, string Example)>(StringComparer.Ordinal);
        foreach (var pair in replication.EntitySnapshot())
        {
            var component = pair.Value;
            if (component == null || component.gameObject == null) continue;
            if (component is Character) ch++; else if (component is Door) dr++; else if (component is Window) wn++; else if (component is Item) it++; else if (component is Inventory) inv++;
            var gameObject = component.gameObject;
            foreach (var mb in gameObject.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                var typeName = mb.GetType().Name;
                if (typeName == component.GetType().Name) continue;             // Primary component.
                if (mb is Inventory) continue;                                   // Handled by a separate protocol.
                if (AuditedCoreTypes.Contains(typeName)) continue;               // Rendering, physics or audio.
                if (replication.Adapters.Resolve(mb) != null) continue;          // Already covered by an adapter.
                if (!unreplicated.TryGetValue(typeName, out var rec)) { rec = (0, gameObject.name); }
                rec.Count++; unreplicated[typeName] = rec;
            }
        }
        log?.LogInfo($"[WORLD-AUDIT] Character={ch} Door={dr} Window={wn} Item={it} Inventory={inv} (total {ch + dr + wn + it + inv})");
        var top = unreplicated.OrderByDescending(kv => kv.Value.Count).Take(30).ToArray();
        if (top.Length == 0) { log?.LogInfo("[WORLD-AUDIT] All child components are covered."); return; }
        foreach (var kv in top)
            log?.LogInfo($"[WORLD-AUDIT] Unreplicated: {kv.Key} x{kv.Value.Count} (example: {kv.Value.Example})");
        if (unreplicated.Count > top.Length) log?.LogInfo($"[WORLD-AUDIT] Additional types omitted: {unreplicated.Count - top.Length}.");
    }

    private void TickHost()
    {
        PruneJoins();
        // Check the registry every thirty seconds for continued world loading.
        if (Time.unscaledTime >= nextRegistryAudit)
        {
            nextRegistryAudit = Time.unscaledTime + 30f;
            log?.LogInfo($"Host registry: {registry?.Count ?? 0} entities, {replication.SharedInventoryCount} shared containers, {RuntimeEntities.PendingCount} runtime entities.");
        }
#if !TOGETHER
        // Notify the host test agent when the world has a ready peer.
        if (TestAgent != null && !TestAgent.IsReady && hostSession != null && readyPeers.Count > 0 && replication != null && replication.SharedInventoryCount > 0)
        {
            TestAgent.MarkReady();
        }
        // Support host tests that do not require a connected client.
        if (TestAgent != null && !TestAgent.IsReady && TestAgent.IsHost && hostSession == null && replication != null && replication.SharedInventoryCount > 0)
        {
            TestAgent.MarkReady();
            log?.LogInfo("[TESTHARNESS] Host test ready. Waiting for a client.");
        }
#endif
        if (Time.unscaledTime >= nextWorldAudit)
        {
            nextWorldAudit = Time.unscaledTime + 60f;
            RunWorldAudit();
        }
        if (Time.unscaledTime >= nextSyncDiag)
        {
            nextSyncDiag = Time.unscaledTime + 10f;
            log?.LogInfo($"[SYNC] host generation={registryGeneration} entities={registry?.Count ?? 0} deltaChanged={replication.LastDeltaChangedCount} deltaSent={replication.LastDeltaSentCount}");
            // Report counts by entity type to isolate replication failures.
            log?.LogInfo($"[SYNC-KIND] Character changed={replication.KindChanged[1]} sent={replication.KindSent[1]} | Door changed={replication.KindChanged[2]} sent={replication.KindSent[2]} | Window changed={replication.KindChanged[3]} sent={replication.KindSent[3]} | Item changed={replication.KindChanged[4]} sent={replication.KindSent[4]} | Inventory changed={replication.KindChanged[5]} sent={replication.KindSent[5]}");
            replication.ResetKindDiagnostics();
        }
        if(hostSession!=null&&!registryDirty&&registry!=null)
            try{EnsureHostExistingLootScaled();}catch(Exception error){log?.LogError($"Host loot scaling failed: {error}");}
        // Isolate each host subsystem so one broken object cannot stop the network loop.
        if (hostSession != null && (readyPeers.Count>0||HasCatchingUpPeers) && !registryDirty && Time.unscaledTime>=nextDelta)
        {
            nextDelta=Time.unscaledTime+(1f/15f); serverTick++;
            try
            {
                var delta=replication.CaptureDeltas();
                var despawns=replication.TakePendingAuthoritativeDespawns();
                if(delta.Length>0||despawns.Length>0)
                {
                    var payload=ReplicationProtocolCodec.Encode(new EntityDeltaMessage(CurrentScene,serverTick,delta,despawns));
                    JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.EntityDelta,payload);
                    foreach(var peer in readyPeers.ToArray())Queue(peer,ProtocolMessageType.EntityDelta,payload);
                    if(despawns.Length>0)log?.LogInfo($"[WORLD-LIFE] Broadcast {despawns.Length} persistent despawns at tick {serverTick}.");
                }
            }
            catch(Exception error){log?.LogError($"Host delta update failed: {error}");}
        }
        if (hostSession != null && (readyPeers.Count>0||HasCatchingUpPeers) && !registryDirty && Time.unscaledTime>=nextInventoryDelta)
        {
            nextInventoryDelta=Time.unscaledTime+0.25f;
            try
            {
                foreach(var inventory in replication.CaptureInventoryDeltas()) BroadcastInventory(inventory);
            }
            catch(Exception error){log?.LogError($"Host inventory update failed: {error}");}
        }
        if(hostSession!=null&&readyPeers.Count>0&&Time.unscaledTime>=nextPose)
        {
            nextPose=Time.unscaledTime+(1f/15f);
            try{SendHostPose();}catch(Exception error){log?.LogError($"Host pose update failed: {error}");}
        }
        if(hostSession!=null&&readyPeers.Count>0&&Time.unscaledTime>=nextProfileAutosave)
        {
            nextProfileAutosave=Time.unscaledTime+ProfileAutosaveSeconds;
            try{foreach(var peer in readyPeers.ToArray())Players.PersistGuestProfile(peer);}catch(Exception error){log?.LogError($"Host profile autosave failed: {error}");}
        }
        if(hostSession!=null && hostRegistryStable && !registryDirty)
        {
            try{Combat.TickHost();}catch(Exception error){log?.LogError($"Host combat update failed: {error}");}
            try{RuntimeEntities.TickHost();}catch(Exception error){log?.LogError($"Host runtime entity update failed: {error}");}
        }
    }

    private void TickClient()
    {
        if(clientSession?.Session.Lifecycle.State==ConnectionState.Ready)
            try{replication.Interpolate(Time.unscaledDeltaTime*12f);}catch(Exception error){log?.LogError($"Client interpolation failed: {error}");}
#if !TOGETHER
        // Notify the client test agent once ready.
        if (TestAgent != null && !TestAgent.IsReady && clientSession?.Session.Lifecycle.State == ConnectionState.Ready && replication != null && replication.SharedInventoryCount > 0)
        {
            TestAgent.MarkReady();
        }
#endif
        if (Time.unscaledTime >= nextSyncDiag)
        {
            nextSyncDiag = Time.unscaledTime + 10f;
            log?.LogInfo($"[SYNC] client generation={replication.RegistryGeneration} bound={replication.BoundEntityCount} delta received={replication.DeltaReceived} applied={replication.DeltaApplied} missing={replication.DeltaMissing}");
            log?.LogInfo($"[SYNC-KIND] Character received={replication.KindReceived[1]} applied={replication.KindApplied[1]} missing={replication.KindMissing[1]} | Door received={replication.KindReceived[2]} applied={replication.KindApplied[2]} missing={replication.KindMissing[2]} | Window received={replication.KindReceived[3]} applied={replication.KindApplied[3]} missing={replication.KindMissing[3]} | Item received={replication.KindReceived[4]} applied={replication.KindApplied[4]} missing={replication.KindMissing[4]} | Inventory received={replication.KindReceived[5]} applied={replication.KindApplied[5]} missing={replication.KindMissing[5]}");
            replication.ResetKindDiagnostics();
        }
        if (Time.unscaledTime >= nextGhostScan)
        {
            nextGhostScan = Time.unscaledTime + 30f;
            ScanGhostDroppedItems();
        }
        TrySendClientRegistryReady();
        RetrySnapshotAcknowledgement();
        if(clientSession?.Session.Lifecycle.State==ConnectionState.Ready&&Time.unscaledTime>=nextPose){nextPose=Time.unscaledTime+(1f/15f);SendLocalPose();}
        if(clientSession!=null&&clientSession.Session.Lifecycle.State==ConnectionState.LoadingSave&&SaveState.LoadStartedAt>0f&&Time.unscaledTime-SaveState.LoadStartedAt>900f)FailClient("SAVE_LOAD_TIMEOUT",new TimeoutException("Save loading timed out after 900 seconds. Check whether loading progress is still advancing."));
        TickClientSaveLoadAssist(); // Recover missed guest loads.
        if(clientSession!=null&&clientSession.Session.Lifecycle.State==ConnectionState.LoadingSave){var loadSeconds=Time.unscaledTime-SaveState.LoadStartedAt;if(loadSeconds>180f){FailClient("LOAD_TIMEOUT",new TimeoutException("Save loading timed out after 180 seconds."));return;}var worldGen=Singleton<WorldGenerator>.Instance;if(worldGen==null){if(Time.unscaledTime>=nextLoadDiag){nextLoadDiag=Time.unscaledTime+5f;LogMessage($"Waiting for WorldGenerator. Scene generation has not started after {loadSeconds:F0} s.");}return;}var percent=(int)worldGen.percentLoaded;SaveState.SetProgress(MultiplayerText.Format($"Loading save… ({percent}%)"));if(Time.unscaledTime>=nextLoadDiag){nextLoadDiag=Time.unscaledTime+5f;LogMessage($"WorldGenerator.percentLoaded={percent}% after {loadSeconds:F0} s.");}var bucket=percent/10;if(bucket>SaveState.LastLoadBucket){SaveState.MarkLoadBucket(bucket);LogMessage($"Save loading {percent}% after {loadSeconds:F0} s.");}}
    }

    private void TrySendClientRegistryReady()
    {
        if (SaveState.IsSnapshotReady || SaveState.IsSnapshotManifestReceived || clientSession == null || !clientSession.HandshakeComplete || registryDirty || !clientCandidatesReady || Player.Instance == null) return;
        if (!SaveState.IsRegistryStabilized) return; // Wait for streaming to finish and the local object set to stabilize.
        var lifecycle = clientSession.Session.Lifecycle;
        if (lifecycle.State == ConnectionState.LoadingSave) lifecycle.MoveTo(ConnectionState.BuildingRegistry);
        if (lifecycle.State != ConnectionState.BuildingRegistry && lifecycle.State != ConnectionState.ApplyingSnapshot) return;
        if (SaveState.IsRegistryRequestSent && Time.realtimeSinceStartup < SaveState.NextRegistryRequestRetry) return;
        SaveState.MarkRegistryRequestSent();
        SaveState.MarkRegistryRequestRetry(Time.realtimeSinceStartup + 5f);
        SaveState.SetProgress("Requesting world state");
        log?.LogInfo($"Sent registry handshake: {clientCandidatesCount} local candidates, digest {clientCandidateDigest}, scene {CurrentScene}.");
        try
        {
            clientSession.Send(ProtocolMessageType.Ready, ReplicationProtocolCodec.Encode(new ReadyMessage(CurrentScene, clientCandidateDigest)));
            if (lifecycle.State == ConnectionState.BuildingRegistry) lifecycle.MoveTo(ConnectionState.ApplyingSnapshot);
        }
        catch (Exception error) { SaveState.ClearRegistryRequestSent(); FailClient("REGISTRY_REQUEST_FAILED", error); }
    }

    public void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        StopNetwork();
        if (ReferenceEquals(Instance, this)) Instance = null;
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (mode == LoadSceneMode.Single || scene == SceneManager.GetActiveScene()) MarkSceneChanged(scene.name);
    }

    private void MarkSceneChanged(string scene)
    {
        lastScene = scene;
        registryDirty = true;
        registry = null;
        RegistryDigest = string.Empty;
        hostRegistryStable = false;
        hostLootScaleScanComplete = false;
        if (hostSession != null)
        {
            ClearJoins(true);
            if (hostRegistryStabilizer != null) StopCoroutine(hostRegistryStabilizer);
            hostRegistryStabilizer = Lobby?.Started == false ? null : StartCoroutine(StabilizeHostRegistry()); // Publish a new registry generation after the scene stabilizes.
        }
        if (hostSession != null)
        {
            Session.Scene = scene;
            BeginChapterChange(scene);
        }
        SceneChanged?.Invoke(scene);
    }

    /// <summary>Commit the same scan to the registry and replication system.</summary>
    private void CommitAuthoritativeRegistry(Component[] components)
    {
        var next = new EntityRegistry<Component>();
        var pairs = new List<KeyValuePair<EntityId, Component>>();
        var collisions = 0;
        foreach (var component in components)
        {
            var id = scanner.ToPersistentId(component);
            try { next.Register(id, component); pairs.Add(new KeyValuePair<EntityId, Component>(id, component)); }
            catch (InvalidOperationException)
            {
                collisions++;
                log?.LogWarning($"Duplicate Darkwood entity id {id} for {component.GetType().Name} at {component.transform.name}.");
            }
        }
        registry = next;
        replication.Rebuild(pairs);
        registryGeneration++;
        ResetJoinEpoch(registryGeneration); // Start a new world epoch and discard pending joins from the old generation.
        RegistryDigest = next.ComputeDigest();
        registryDirty = false;
        log?.LogInfo($"Registry generation {registryGeneration} ready: {next.Count} entities, {collisions} ID conflicts, digest {RegistryDigest}, scene {CurrentScene}.");
    }
}
