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
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;


namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    private bool f8WasDown;
    private void PollHotkeys()
    {
        var f1 = Input.GetKey(KeyCode.F1); var f2 = Input.GetKey(KeyCode.F2); var f3 = Input.GetKey(KeyCode.F3); var f8 = Input.GetKey(KeyCode.F8);
        try
        {
            if (f1 && !f1WasDown && !IsHost && !IsClient) StartHost();
            if (f2 && !f2WasDown && !InLobby) ConnectClient();
            if (f3 && !f3WasDown) { StopNetwork(); log?.LogInfo("Multiplayer session stopped."); }
            if (f8 && !f8WasDown) DumpSelectedEntityTrace();
        }
        catch (Exception error) { log?.LogError($"Standalone network command failed: {error}"); }
        finally { f1WasDown = f1; f2WasDown = f2; f3WasDown = f3; f8WasDown = f8; }
    }

    /// <summary>F8 prints the entity ID and components under the pointer.
    /// Compare the same trap on host and client.</summary>
    private void DumpSelectedEntityTrace()
    {
        var player = Player.Instance;
        var target = player != null ? player.selectedObject : null;
        if (target == null) { log?.LogInfo("[WORLD-TRACE] Point at a world object and press F8."); return; }
        Component component = target.GetComponent<Inventory>();
        if (component == null) component = target.GetComponent<Character>();
        if (component == null) component = target.GetComponent<Door>();
        if (component == null) component = target.GetComponent<Window>();
        if (component == null) component = target.GetComponent<Item>();
        if (component == null) { log?.LogInfo($"[WORLD-TRACE] {target.name} has no synchronized component."); return; }
        if (!replication.TryGetId(component, out var id)) { log?.LogInfo($"[WORLD-TRACE] {target.name} has no entity ID yet. Wait for the connection to finish."); return; }
        var adapter = replication.Adapters.Resolve(component);
        var extra = Array.Empty<byte>();
        if (adapter != null) { try { extra = adapter.Capture(component); } catch (Exception) { } }
        var hash = extra.Length > 0 ? $"{BitConverter.ToString(System.Security.Cryptography.SHA256.Create().ComputeHash(extra),0,4).Replace("-","")}" : "n/a";
        log?.LogInfo($"[WORLD-TRACE] id={id} type={component.GetType().Name} name={target.name} schema={(adapter?.SchemaId ?? 0)} extraHash={hash} pos=({component.transform.position.x:F1},{component.transform.position.y:F1},{component.transform.position.z:F1}) side={(Session.IsHost ? "HOST" : "CLIENT")}");
    }

    private void OnHandshakeSucceeded()
    {
        Session.LocalPeerId = clientSession?.PeerId ?? -1;
        Session.SessionId = clientSession?.HostSessionId ?? Guid.Empty;
        Session.IsMultiplayerActive = true;
        log?.LogInfo($"Handshake succeeded. Player {clientSession?.PeerId} joined host session {clientSession?.HostSessionId}.");
#if TOGETHER
        // PrologueLobby holds this request until every guest has joined.
        clientSession?.Send(ProtocolMessageType.SaveTransferRequest, ReplicationProtocolCodec.Encode(new SaveTransferRequest(Guid.NewGuid())));
#else
        // Wait for the host to admit this peer after the world is stable.
#endif
    }
    private void OnHandshakeFailed(string error)
    {
        Session.IsMultiplayerActive = false;
        Session.Error = error;
        log?.LogError($"Connection failed: {ConnectionErrors.Describe(error, SessionPort)}. Details: {error}");
    }
    private void OnPeerAccepted(int connectionId)
    {
        var key = "player";
        if (hostSession != null && hostSession.TryGetPeerGuestKey(connectionId, out var guestKey) && !string.IsNullOrWhiteSpace(guestKey)) key = DarkwoodPlayerService.NormalizeGuestKey(guestKey);
        if (Lobby?.Join(connectionId, "Player " + connectionId) == true) lobbyDirty = true;
        Players.SetGuestKey(connectionId, key);
        if (entry.Waiting) PublishEntry();
        log?.LogInfo($"Accepted peer {connectionId}.");
    }
    private void OnPeerRejected(int connectionId, string error) => log?.LogWarning($"Rejected connection from player {connectionId}: {error}");
    private void OnPeerDisconnected(int connectionId)
    {
        if (Lobby?.Leave(connectionId) == true) lobbyDirty = true;
        chapterPeers.Remove(connectionId);
        guestDrags.Remove(connectionId);
        flowSequence.Remove(connectionId);
        commitHandlers?.ReleasePeer(connectionId);
        Players.PersistGuestProfile(connectionId);
        readyPeers.Remove(connectionId);
        loadedLocations.Remove(connectionId);
        if (entry.Waiting) ResetEntry(false);
        Combat.OnPeerDisconnected(connectionId); // The combat service clears health, attacks and rescue state.
        outgoing.Remove(connectionId);ReleaseJoin(connectionId);RuntimeEntities.ReleasePeer(connectionId);SaveState.OnPeerDisconnected(connectionId);Players.OnPeerDisconnected(connectionId); // The player service clears remote state.
    }

    private void OnHostMessage(int peer,ProtocolEnvelope envelope)
    {
        try
        {
#if !TOGETHER
            if (envelope.MessageType == ProtocolMessageType.LobbyReady)
            {
                if (Lobby?.SetReady(peer, envelope.Payload) == true) lobbyDirty = true;
                return;
            }
            if (Lobby?.Admitted(peer) != true) return;
#endif
            if (
#if !TOGETHER
                !(TestAgent != null && envelope.MessageType == ProtocolMessageType.TestControl) &&
#endif
                !HostMessagePolicy.Accepts(envelope.MessageType, readyPeers.Contains(peer), Players.IsInventoryBootstrapReady(peer)))
            {
                log?.LogWarning($"[AUTHORITY] ignored {envelope.MessageType} peer={peer}");
                return;
            }
            if(!DispatchToRouter(new PeerContext(peer,false),envelope))
                log?.LogWarning($"Host ignored unknown message {envelope.MessageType} from player {peer}.");
        }
        catch(Exception error){log?.LogError($"Host protocol handler failed for peer {peer}: {error}");Queue(peer,ProtocolMessageType.Error,ReplicationProtocolCodec.Encode(new ProtocolErrorMessage("HOST_HANDLER_FAILED",error.Message)));}
    }

    private void OnClientMessage(ProtocolEnvelope envelope)
    {
        try
        {
            if (returnChapter.Length != 0) return;
#if !TOGETHER
            if (envelope.MessageType == ProtocolMessageType.LobbyRoster)
            {
                Lobby = RoomLobby.Decode(envelope.Payload, LocalPeerId);
                return;
            }
            if (envelope.MessageType == ProtocolMessageType.LobbyEnter)
            {
                if (Lobby?.Started != true || !Lobby.Members.Any(m => m.Id == LocalPeerId && m.Ready)) return;
                Lobby = null;
                clientSession?.Send(ProtocolMessageType.SaveTransferRequest, ReplicationProtocolCodec.Encode(new SaveTransferRequest(Guid.NewGuid())));
                return;
            }
#endif
            if(!DispatchToRouter(new PeerContext(0,true),envelope))
                log?.LogWarning($"Client ignored unknown message {envelope.MessageType}.");
        }
        catch(Exception error){FailClient("CLIENT_PROTOCOL_FAILED",error);}
    }

    private void PrepareSave(int peer)
    {
        if (readyPeers.Contains(peer) || saveWindows.ContainsKey(peer) || joinStates.ContainsKey(peer)) return;
        if (!hostRegistryStable || registryDirty || !HostWorldLoaded)
        {
            if (!pendingSavePeers.ContainsKey(peer)) pendingSavePeers.Add(peer, Time.unscaledTime);
            log?.LogInfo($"[WORLD-GATE] peer={peer} waiting for loaded world and stable registry");
            return;
        }
        var manager=Singleton<SaveManager>.Instance;if(manager==null)throw new InvalidOperationException("SaveManager is unavailable.");
        var profile=global::Core.currentProfile;
        if(profile==null||!profile.Active)
        {
            // Resolve the profile from the list when quick load leaves no active selection.
            var state=manager.loadGameProfiles();
            if(state?.profiles!=null){global::Core.profiles=state.profiles;profile=state.profiles.FirstOrDefault(p=>p!=null&&p.Active);if(profile!=null){global::Core.currentProfile=profile;manager.updateFilePaths();log?.LogWarning("Restored the host's active profile from the profile list.");}}
        }
        if(profile==null||!profile.Active)throw new InvalidOperationException("Host has no active save profile.");
        if (manager.dontSave || !WorldFlowCodec.IsChapter(CurrentScene) ||
            (profile.chapter >= 2 ? "chapter2" : "chapter1") != CurrentScene)
            throw new InvalidOperationException("Host chapter/profile not ready to save");
        // Back up the host's local profile before sending it to a guest.
        DarkwoodSaveBackup.BackupActiveProfile(manager.baseSaveDirectory,profile.id,"Before sending the host save");
        // Preserve the game's native save format when preparing the transfer.
        // A chapter switch requires a fresh static world in addition to the dynamic save.
        manager.Save(true, true, true, forceChapterSave, false, true, false);
        manager.saveProfilesFile();
        log?.LogInfo($"[CHAPTER] saved scene={CurrentScene} static={forceChapterSave} peer={peer}");
        var bundle=DarkwoodSaveBundle.BuildForClient(manager.baseSaveDirectory,profile.id);var id=Guid.NewGuid();SaveState.SetSentSave(peer,id);
        forceChapterSave = false;
        // Saving a newly visited location can reassign save UIDs. Describe exactly
        // this save, retaining network IDs and including late-bound room objects.
        // A concurrent join must not replace the manifest for this peer.
        var bindings = scanner.BuildAuthoritativeDescriptors(replication.EntitySnapshot().Where(x => x.Key.IsPersistent));
        saveWindows[peer] = (new SaveJoinWindow(id, worldEpoch, Time.unscaledTime), bindings);
        CreateFlowTrialDrop();
        var chunks=ChunkTransferAssembler.Split(bundle,128*1024);Queue(peer,ProtocolMessageType.SaveTransferManifest,ReplicationProtocolCodec.Encode(new SaveTransferManifest(id,profile.id,bundle.LongLength,chunks.Length,ChunkTransferAssembler.Hash(bundle),$"Day {profile.day}, chapter {profile.chapter}")));for(var i=0;i<chunks.Length;i++)Queue(peer,ProtocolMessageType.SaveTransferChunk,ReplicationProtocolCodec.Encode(new SaveTransferChunk(id,i,chunks.Length,chunks[i],ChunkTransferAssembler.Hash(chunks[i]))),"save",i,chunks.Length);log?.LogInfo($"Prepared save for player {peer} transfer={id} bytes={bundle.Length} chunks={chunks.Length}.");
    }

    private void ReceiveSaveChunk(SaveTransferChunk chunk)
    {
        if(!SaveState.AcceptSaveChunk(chunk))return;
        var data=SaveState.FinishSaveReceive();
        var manifest=SaveState.PendingSaveManifest;
        InstallDownloadedSave(data,manifest.ProfileId);
        clientSession?.Send(ProtocolMessageType.SaveTransferApplied,ReplicationProtocolCodec.Encode(new SaveTransferApplied(manifest.TransferId,manifest.ProfileId,"isolated-client-save")));
        StartCoroutine(LoadDownloadedSave(manifest.ProfileId));
    }

    private void InstallDownloadedSave(byte[] data,int profile)
    {
        // Use a unique profile directory for every guest session.
        // Keep the session directory for recovery. Never write to local player slots.
        var key=HostKey();
        var sessionId=SaveIsolationCoordinator.BeginSession(key);
        var sessionRoot=SaveIsolationCoordinator.CurrentSessionRoot;
        var profileDir=SaveIsolationCoordinator.CurrentProfileDirectory;
        var staging=Path.Combine(sessionRoot,".incoming-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var extracted=DarkwoodSaveBundle.Extract(data,staging);
            if(extracted!=profile)throw new InvalidDataException("Downloaded profile ID mismatch.");
            // Bundle paths include the native profile prefix.
            var extractedProfileDir=Path.Combine(staging,"prof"+profile);
            if(!File.Exists(Path.Combine(extractedProfileDir,"sav.dat"))||!File.Exists(Path.Combine(extractedProfileDir,"savs.dat")))throw new InvalidDataException("Downloaded profile is missing a required file (prof"+profile+"/sav.dat or savs.dat).");
            var previous=Path.Combine(sessionRoot,"previous-"+DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
            var movedOld=false;
            if(Directory.Exists(profileDir)){Directory.Move(profileDir,previous);movedOld=true;}
            try{ Directory.Move(staging,profileDir); }
            catch
            {
                if(movedOld&&Directory.Exists(previous)&&!Directory.Exists(profileDir)){try{Directory.Move(previous,profileDir);}catch(Exception){/* Recover on the next startup scan. */}}
                throw;
            }
            Directory.CreateDirectory(Path.Combine(sessionRoot,"journal"));
            Directory.CreateDirectory(Path.Combine(sessionRoot,"recovery"));
            SaveIsolationCoordinator.MarkReady("installed");
            ActiveClientSaveDirectory=profileDir;
#if TOGETHER
            CoopSaves.MountDownloaded(profileDir);
#endif
            SaveHostSnapshot(key,data);
            log?.LogInfo($"Installed the downloaded profile in {profileDir} (session={sessionId}).");
        }
        catch
        {
            try{if(Directory.Exists(staging))Directory.Delete(staging,true);}catch(Exception){}
            SaveIsolationCoordinator.EndSession("install-failed");
            throw;
        }
    }

    private static void SaveHostSnapshot(string hostKey,byte[] data)
    {
        try
        {
            var dir=DarkwoodMultiplayerFramework.Core.SaveIsolationPlan.HostSnapshotDirectory(
#if TOGETHER
                CoopSavePaths.Root,
#else
                Paths.BepInExRootPath,
#endif
                hostKey);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir,"save.bundle"),data);
        }
        catch(Exception error){DarkwoodAdapterRuntime.LogMessage("[SAVE-ISOLATION] Host snapshot write failed. Continuing the session: "+error.Message);}
    }

    private IEnumerator LoadDownloadedSave(int profileId)
    {
        yield return null;
        // Keep yielding load operations outside the exception handler.
        if(clientSession==null||!clientSession.HandshakeComplete||clientSession.Session.Lifecycle.State==ConnectionState.Failed){FailClient("CLIENT_DISCONNECTED",new InvalidOperationException("Disconnected. Cancelled save loading."));yield break;}
        var activeSceneName0=UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var inChapterScene=activeSceneName0=="chapter1"||activeSceneName0=="chapter2";
        var worldGen0=Singleton<WorldGenerator>.Instance;
        var loadingNow0=worldGen0!=null&&worldGen0.percentLoaded<90f;
        if(inChapterScene&&worldGen0!=null)
        {
            var currentManager=Singleton<SaveManager>.Instance;
            if(currentManager!=null)AttachLoadFinishedCallback(currentManager);
            if(loadingNow0){SaveState.MarkLoadStarted(Time.unscaledTime);log?.LogInfo($"Already restoring this scene ({(int)worldGen0.percentLoaded}%). Waiting for completion.");yield break;}
            if(clientWorldFreshForSession&&worldGen0.percentLoaded>=90f){log?.LogInfo($"World restored for this session ({(int)worldGen0.percentLoaded}%). Continuing the join.");OnDownloadedSaveFinished();yield break;}
            // A scene left by a failed connection may contain stale multiplayer state.
        }
        if(inChapterScene&&worldGen0!=null&&!loadingNow0&&!clientWorldFreshForSession&&everLoadedDmfWorld)
        {
            // Reloading a stale multiplayer world can invalidate persistent game singletons.
            FailClient("CLEAN_START_REQUIRED",new InvalidDataException("A previous connection left the world in an invalid state. Restart Darkwood and reconnect from the main menu."));
            yield break;
        }
        // A clean solo scene or menu can load directly.
        clientWorldFreshForSession=false;
        SaveState.SetProgress("Loading save");SaveState.MarkLoadStarted(Time.unscaledTime);
        // Install the save and switch scenes.
        try{
        var manager=Singleton<SaveManager>.Instance;if(manager==null)throw new InvalidOperationException("Save manager unavailable.");var state=manager.loadGameProfiles();if(state?.profiles==null)throw new InvalidDataException("Downloaded profile information unavailable.");var profile=state.profiles.FirstOrDefault(p=>p!=null&&p.id==profileId&&p.Active);if(profile==null)throw new InvalidDataException("Downloaded profile information unavailable.");if (expectedChapter.Length != 0 && expectedChapter != (profile.chapter >= 2 ? "chapter2" : "chapter1"))
            throw new InvalidDataException("Downloaded save belongs to another chapter");
        global::Core.profiles=state.profiles;global::Core.currentProfile=profile;manager.updateFilePaths();if(clientSession.Session.Lifecycle.State==ConnectionState.SaveTransfer)clientSession.Session.Lifecycle.MoveTo(ConnectionState.LoadingSave);
        // Bind the completion callback when loading begins on the new scene's save manager.
        // Ensure the generator selects the saved world rather than creating a tutorial world.
        // Reset the initialization flag so the new scene runs Core.init again.
        global::Core.coreStarted=false;                          // Allow native scene initialization.
        global::Core.loadingGame=true;global::Core.loadedGame=true;global::Core.forbidInputs=true;
        var controller=Singleton<Controller>.Instance;
        if(controller!=null){controller.buttonsDisabled=true;try{controller.unloadTextures();}catch(Exception){}}
        try{global::Core.unpause();}catch(Exception){}            // Release the pause and time scale locks.
        SaveState.ClientSaveLoadPending=true;DarkwoodLoadFinishedPatch.ResetAttempts();
        LogMessage($"Switching to chapter scene {(profile.chapter>=2?"chapter2":"chapter1")} and starting native save restoration.");UnityEngine.SceneManagement.SceneManager.LoadScene(profile.chapter>=2?"chapter2":"chapter1");global::Core.mainMenu=false;
        }catch(Exception error){FailClient("SAVE_LOAD_FAILED",error);}
    }

    private void OnDownloadedSaveFinished()
    {
        SaveState.ClientSaveLoadPending=false;LogMessage($"Save load completion callback received after {(SaveState.LoadStartedAt>0f?Time.unscaledTime-SaveState.LoadStartedAt:0f):F1} s.");
        if(Time.timeScale<=0.01f){Time.timeScale=1f;LogMessage("Restored time scale to 1 after loading.");}
        // Release input restrictions installed while loading the guest save.
        global::Core.forbidInputs=false;var controller=Singleton<Controller>.Instance;if(controller!=null)controller.buttonsDisabled=false;clientWorldFreshForSession=true;everLoadedDmfWorld=true;
        var manager=Singleton<SaveManager>.Instance;if(manager!=null)manager.onFinishedLoading=(saveDelegate)Delegate.Remove(manager.onFinishedLoading,new saveDelegate(OnDownloadedSaveFinished));if(clientSession==null||!clientSession.HandshakeComplete||clientSession.Session.Lifecycle.State==ConnectionState.Failed){log?.LogWarning("Disconnected. Ignoring the save completion callback.");return;}if(clientSession.Session.Lifecycle.State==ConnectionState.LoadingSave)clientSession.Session.Lifecycle.MoveTo(ConnectionState.BuildingRegistry);registryDirty=true;StartCoroutine(WaitForRegistryThenReady());
    }

    /// <summary>Attach the callback once to the save manager that runs Load.
    /// The menu's save manager is a scene singleton.
    /// Loading the scene replaces it, so register on the new instance.</summary>
    internal static void AttachLoadFinishedCallback(SaveManager manager)
    {
        var runtime = Instance;
        if (runtime == null) return;
        manager.onFinishedLoading = (saveDelegate)Delegate.Remove(manager.onFinishedLoading, new saveDelegate(runtime.OnDownloadedSaveFinished));
        manager.onFinishedLoading = (saveDelegate)Delegate.Combine(manager.onFinishedLoading, new saveDelegate(runtime.OnDownloadedSaveFinished));
    }

    private IEnumerator WaitForRegistryThenReady()
    {
        var deadline=Time.realtimeSinceStartup+90f;
        // Wait for three matching scans before binding objects streamed in after loading.
        var previousFingerprint = string.Empty;
        var stableChecks = 0;
        var candidates = Array.Empty<LocalEntityCandidate>();
        while(Time.realtimeSinceStartup<deadline)
        {
            if(Player.Instance==null){yield return null;continue;}
            candidates=scanner.BuildLocalCandidates(out var comps);
            var fingerprint = ScanFingerprint(comps); // Compare the types and instance IDs, not just the count.
            if(fingerprint==previousFingerprint)
            {
                stableChecks++;
                if(stableChecks>=3)break;
            }
            else
            {
                stableChecks=0;
                previousFingerprint=fingerprint;
            }
            yield return new WaitForSecondsRealtime(1f);
        }
        try
        {
            if(Player.Instance==null)throw new InvalidOperationException("Local scene was not ready within 90 seconds.");
            registryDirty=false; // Clear the dirty flag so the guest handshake can proceed.
            clientCandidatesReady=true;
            clientCandidatesCount=candidates.Length;
            clientCandidateDigest=CandidateDigest(candidates);
            if(stableChecks<3)log?.LogWarning($"Local scan timed out with {candidates.Length} candidates. Retrying readiness.");
            log?.LogInfo($"Client scan stable: {candidates.Length} entities, digest {clientCandidateDigest}.");
            SaveState.MarkRegistryStabilized();
            TrySendClientRegistryReady();
        }
        catch(Exception error){FailClient("REGISTRY_BUILD_FAILED",error);}
    }

    /// <summary>Guest candidate digest for diagnostics only.</summary>
    private static string CandidateDigest(LocalEntityCandidate[] candidates)
    {
        var items=new List<string>(candidates.Length);
        foreach(var c in candidates)items.Add(c.ComponentType+":"+c.SaveableUid);
        items.Sort(StringComparer.Ordinal);
        ulong hash=14695981039346656037UL;
        foreach(var s in items)foreach(var b in System.Text.Encoding.UTF8.GetBytes(s)){hash^=b;hash*=1099511628211UL;}
        return hash.ToString("X16").Substring(0,16);
    }

    private void PrepareSnapshot(int peer,ReadyMessage ready)
    {
        if (joinStates.ContainsKey(peer) || readyPeers.Contains(peer)) return;
        if (!saveWindows.TryGetValue(peer, out var saved)) { AbortJoin(peer, "missing save window"); return; }
        var stableGate = EntityBindingGate.SnapshotReady(hostRegistryStable);
        if (stableGate != null)
        {
            SaveState.SetPendingSnapshotRequest(peer, ready);
            SaveState.SetProgress("Waiting for host world");
            log?.LogInfo($"Peer {peer} ready. Holding the snapshot until the registry stabilizes ({stableGate}).");
            return;
        }
        if(!string.Equals(ready.Scene,CurrentScene,StringComparison.Ordinal)){Queue(peer,ProtocolMessageType.Error,ReplicationProtocolCodec.Encode(new ProtocolErrorMessage("SCENE_MISMATCH",$"host={CurrentScene};client={ready.Scene}")));return;}
        EnsureHostExistingLootScaled();
        if(!hostLootScaleScanComplete)
        {
            SaveState.SetPendingSnapshotRequest(peer,ready);
            SaveState.SetProgress("Preparing loot");
            log?.LogInfo($"Peer {peer} handshake is valid; delaying world snapshot until shared-container preparation completes.");
            return;
        }
        if(!string.Equals(ready.RegistryDigest,RegistryDigest,StringComparison.Ordinal))log?.LogWarning($"[SYNC] Peer {peer} local candidate digest differs (host={RegistryDigest}, client={ready.RegistryDigest}); sending authoritative binding manifest + snapshot.");
        if(SaveState.TryGetSentSnapshot(peer,out _))return;
        // Send the binding manifest first.
        var authoritativeDescriptors = saved.Bindings;
        if (authoritativeDescriptors.Length == 0) { log?.LogError($"Cannot send bindings to player {peer}. Host registry is empty."); return; }
        var transferId = Guid.NewGuid();
        var bindingManifestBytes = ReplicationProtocolCodec.Encode(authoritativeDescriptors);
        var chunks = ChunkTransferAssembler.Split(bindingManifestBytes, 64 * 1024);
        Queue(peer, ProtocolMessageType.EntityBindingManifest, ReplicationProtocolCodec.Encode(new EntityBindingManifest(transferId, bindingManifestBytes.LongLength, chunks.Length, ChunkTransferAssembler.Hash(bindingManifestBytes), CurrentScene, registryGeneration, authoritativeDescriptors.Length)));
        for (var i = 0; i < chunks.Length; i++) Queue(peer, ProtocolMessageType.EntityBindingChunk, ReplicationProtocolCodec.Encode(new EntityBindingChunk(transferId, i, chunks.Length, chunks[i], ChunkTransferAssembler.Hash(chunks[i]))), "Object list", i, chunks.Length);
        log?.LogInfo($"Sent player {peer} binding generation {registryGeneration}: {authoritativeDescriptors.Length} descriptors, {bindingManifestBytes.Length} bytes, {chunks.Length} chunks.");
        // Apply the snapshot only after binding.
        var id = Guid.NewGuid();
        // A late joiner's snapshot must not consume pending deltas for other players.
        var updateBaseline = readyPeers.Count == 0 && !HasCatchingUpPeers;
        JoinBeginSnapshot(peer, id, hostSession!.SessionId, registryGeneration, serverTick);
        try
        {
            var entities = replication.Snapshot(updateBaseline);
            var inventories = replication.CaptureInventorySnapshot(updateBaseline);
            var revision = JoinCommitSnapshot(peer);
            var spawns = RuntimeEntities.CaptureSnapshotSpawns(entities);
            var state = DarkwoodWorldSnapshotCodec.Encode(CurrentScene, RegistryDigest, serverTick, entities, inventories, spawns);
            RuntimeEntities.MarkSnapshotRecipients(peer, spawns);
            log?.LogInfo($"[RUNTIME-BASE] peer={peer} count={spawns.Length}");
            SaveState.SetSentSnapshot(peer, id);
            var snapshotChunks = ChunkTransferAssembler.Split(state, 64 * 1024);
            var manifest = new WorldSnapshotManifest(id, state.LongLength, snapshotChunks.Length, ChunkTransferAssembler.Hash(state),
                CurrentScene, RegistryDigest, serverTick, revision);
            Queue(peer, ProtocolMessageType.WorldSnapshotManifest, ReplicationProtocolCodec.Encode(manifest));
            for (var i = 0; i < snapshotChunks.Length; i++)
                Queue(peer, ProtocolMessageType.WorldSnapshotChunk, ReplicationProtocolCodec.Encode(
                    new WorldSnapshotChunk(id, i, snapshotChunks.Length, snapshotChunks[i], ChunkTransferAssembler.Hash(snapshotChunks[i]))),
                    "world snapshot", i, snapshotChunks.Length);
            log?.LogInfo($"Prepared snapshot for player {peer} id={id} entities={entities.Length} inventories={inventories.Length} bytes={state.Length} registry={RegistryDigest}.");
        }
        catch (Exception error) { AbortJoin(peer, error.Message); }
    }

    private void EnsureHostExistingLootScaled()
    {
        if(hostSession==null||hostLootScaleScanStarted||hostLootScaleScanComplete||ConfiguredPlayerCount<=1||registry==null)return;
        hostLootScaleScanStarted=true;
        hostLootScaleCoroutine=StartCoroutine(ScaleExistingLootCoroutine());
    }

    private IEnumerator ScaleExistingLootCoroutine()
    {
        var inventories=new List<Inventory>();
        foreach(var component in scanner.ScanScene())
        {
            if(component is Inventory inventory && (inventory.invType==Inventory.InvType.itemInv||inventory.invType==Inventory.InvType.deathDrop)) inventories.Add(inventory);
            if((inventories.Count%32)==0)yield return null;
        }
        var hostToken=HostSaveToken();var scenePrefix=hostToken+"|"+CurrentScene+"|";var legacyLedger=scaledHostInventoryKeys.Any(value=>value.StartsWith(scenePrefix,StringComparison.Ordinal));var scaled=0;var migrated=0;var processed=0;
        foreach(var inventory in inventories)
        {
            var id=scanner.ToPersistentId(inventory);var key=hostToken+"|"+CurrentScene+"|"+id.Value.ToString("X16");
            if(scaledHostInventoryKeys.Add(key))
            {
                // alpha.8 used the pre-indexed EntityId. If its ledger already
                // contains this save/scene, keep the existing scaled quantities
                // and migrate the entries instead of multiplying them again.
                if(legacyLedger){migrated++;}
                else{DarkwoodLootScalingPatch.ScaleExistingInventory(inventory,ConfiguredPlayerCount);scaled++;}
            }
            processed++;
            if((processed%8)==0){SaveState.SetProgress(MultiplayerText.Format($"Preparing shared containers: {processed}/{inventories.Count}"));yield return null;}
        }
        hostLootScaleScanComplete=true;hostLootScaleScanStarted=false;hostLootScaleCoroutine=null;
        if(scaled>0)SaveLootScaleLedger();
        SaveState.SetProgress(string.Empty);
        log?.LogInfo($"Prepared containers for {ConfiguredPlayerCount} players. Scanned {inventories.Count}, expanded {scaled}, migrated {migrated} old records.");
        foreach(var request in SaveState.DrainPendingSnapshotRequests())
        {
            if(hostSession!=null)PrepareSnapshot(request.Key,request.Value);
        }
    }

    internal string HostSaveToken()
    {
#if TOGETHER
        if (CoopSaves.IsHost) return "world-" + CoopSaves.WorldId;
#endif
        // Saving rewrites savs.dat, making its creation time unsuitable as a world identity.
        try
        {
            var manager=Singleton<SaveManager>.Instance;
            var dir=manager!=null&&!string.IsNullOrEmpty(manager.staticFile)?Path.GetDirectoryName(manager.staticFile):string.Empty;
            if(!string.IsNullOrEmpty(dir))return Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar))+"|"+(global::Core.currentProfile?.id??-1);
        }
        catch{}
        return "profile:"+(global::Core.currentProfile?.id??-1);
    }

    private void LoadLootScaleLedger()
    {
        scaledHostInventoryKeys.Clear();
        try{if(File.Exists(lootScaleLedgerPath))foreach(var line in File.ReadAllLines(lootScaleLedgerPath))if(!string.IsNullOrWhiteSpace(line))scaledHostInventoryKeys.Add(line.Trim());}
        catch(Exception error){log?.LogWarning("Failed to read container expansion records: "+error.Message);}
    }

    private void SaveLootScaleLedger()
    {
        try{Directory.CreateDirectory(Path.GetDirectoryName(lootScaleLedgerPath));File.WriteAllLines(lootScaleLedgerPath,scaledHostInventoryKeys.OrderBy(value=>value).ToArray());}
        catch(Exception error){log?.LogWarning("Failed to save container expansion records: "+error.Message);}
    }

    private void ReceiveSnapshotChunk(WorldSnapshotChunk chunk)
    {
        if(!SaveState.AcceptSnapshotChunk(chunk))return;
        var bytes=SaveState.FinishSnapshotReceive();
        var manifest=SaveState.PendingSnapshotManifest;
        var snapshot=DarkwoodWorldSnapshotCodec.Decode(bytes);if(snapshot.Scene!=CurrentScene||snapshot.Scene!=manifest.Scene)throw new InvalidDataException("World snapshot scene mismatch.");if(snapshot.RegistryDigest!=manifest.RegistryDigest)throw new InvalidDataException($"Snapshot digest mismatch: payload={snapshot.RegistryDigest} manifest={manifest.RegistryDigest}.");if(snapshot.ServerTick!=manifest.ServerTick)throw new InvalidDataException("World snapshot tick mismatch.");
#if TOGETHER
        RuntimeEntities.ApplyRuntimeSnapshot(snapshot.RuntimeSpawns);
#else
        foreach (var spawn in snapshot.RuntimeSpawns)
            if (!RuntimeEntities.TryApplySnapshotSpawn(spawn))
                throw new InvalidDataException($"Failed to bind runtime baseline {spawn.RuntimeEntityId}");
#endif
        log?.LogInfo($"[RUNTIME-BASE] applied={snapshot.RuntimeSpawns.Length}");
        var stats = replication.ApplySnapshot(snapshot.Entities);
        // Require every critical character binding.
        var gate = EntityBindingGate.Evaluate(stats, EntityKindWire.Character);
        if (gate != null)
        {
            var details = string.Join(" | ", stats.MissingDetails.ToArray());
            FailClient("ENTITY_BINDING_INCOMPLETE", new InvalidDataException($"{gate} first 20 missing: {details}"));
            return;
        }
        // Check tolerances for doors, windows and other essential objects.
        var criticalMissing = EntityBindingGate.CountMissing(stats, EntityKindWire.Door, EntityKindWire.Window, EntityKindWire.Item, EntityKindWire.Inventory);
        if (criticalMissing > 0 && !SnapshotTolerance.Tolerate(criticalMissing, stats.Received))
        {
            var details2 = string.Join(" | ", stats.MissingDetails.ToArray());
            FailClient("ENTITY_BINDING_INCOMPLETE", new InvalidDataException($"Missing critical bindings exceed tolerance ({criticalMissing}/{stats.Received}). First 20 missing: {details2}"));
            return;
        }
var appliedInventories=0;var failedInventories=0;var loggedFailures=0;var skippedDeathDrop=0;foreach(var inventory in snapshot.Inventories){if(replication.Apply(inventory)){appliedInventories++; SeedClientContainerRevision(new EntityId(inventory.Value, inventory.Persistent),checked((uint)inventory.Revision));}else if(inventory.InventoryType==(int)Inventory.InvType.deathDrop){skippedDeathDrop++;}else{failedInventories++;missingEntities.Add(new EntityId(inventory.Value,inventory.Persistent));if(loggedFailures<8){loggedFailures++;log?.LogError($"Cannot bind container id={inventory.Value:X16} name={inventory.Name} position=({inventory.X:F1},{inventory.Y:F1},{inventory.Z:F1}) type={inventory.InventoryType}. Client candidates: {replication.DescribeNearestInventory(inventory)}");}}}if(failedInventories>0){if(!DarkwoodMultiplayerFramework.Core.SnapshotTolerance.Tolerate(failedInventories,snapshot.Inventories.Length))throw new InvalidDataException($"Failed to restore {failedInventories} shared containers out of {replication.SharedInventoryCount} on this client. Join blocked.");log?.LogWarning($"Skipped {failedInventories}/{snapshot.Inventories.Length} shared containers awaiting runtime spawns.");}if(skippedDeathDrop>0)log?.LogWarning($"Skipped {skippedDeathDrop} independently generated death drops.");if (stats.Missing > 0) log?.LogWarning($"[SYNC] First 20 missing snapshot entries: {string.Join(" | ", stats.MissingDetails.ToArray())}");
        clientCatchUp = new ClientJoinCatchUp(manifest.SnapshotId, lastBindingGeneration, manifest.WorldRevision);
        log?.LogInfo($"[JOIN] client snapshot={manifest.SnapshotId} epoch={lastBindingGeneration} baseRev={manifest.WorldRevision}");
        SaveState.RecordSnapshotApplied(new WorldSnapshotApplied(manifest.SnapshotId,snapshot.Scene,snapshot.RegistryDigest,snapshot.ServerTick,stats.Applied));
        SendSnapshotAcknowledgement();
        log?.LogInfo($"Applied snapshot received={stats.Received} applied={stats.Applied} missing={stats.Missing} stale={stats.Stale} containers={appliedInventories}/{snapshot.Inventories.Length} tick={snapshot.ServerTick}. Waiting for host.");
    }

    private ChunkTransferAssembler? bindingAssembler;
    private EntityBindingManifest pendingBindingManifest;

    internal void BeginBindingReceive(EntityBindingManifest manifest)
    {
        bindingAssembler = new ChunkTransferAssembler(manifest.TransferId, manifest.TotalBytes, manifest.ChunkCount, manifest.Sha256);
        pendingBindingManifest = manifest;
        log?.LogInfo($"Receiving binding generation {manifest.Generation}: {manifest.EntityCount} descriptors, {manifest.TotalBytes} bytes, {manifest.ChunkCount} chunks.");
    }

    internal void ReceiveBindingChunk(EntityBindingChunk chunk)
    {
        if (bindingAssembler == null) return;
        bindingAssembler.Add(chunk.TransferId, chunk.Index, chunk.Total, chunk.Data, chunk.Hash);
        if (!bindingAssembler.IsComplete) return;
        var bytes = bindingAssembler.Build(); // Verify the complete payload.
        bindingAssembler = null;
        var entries = ReplicationProtocolCodec.DecodeEntityBindingEntries(bytes);
        if (entries.Length != pendingBindingManifest.EntityCount)
        {
            FailClient("BINDING_COUNT_MISMATCH", new InvalidDataException($"Binding count mismatch: manifest={pendingBindingManifest.EntityCount} actual={entries.Length}."));
            return;
        }
        CompleteEntityBinding(entries, pendingBindingManifest.Generation);
    }

    private void CompleteEntityBinding(EntityBindingEntryWire[] entries, int generation)
    {
        var candidates = scanner.BuildLocalCandidates(out var localComponents);
        var outcome = new EntityBindingMatcher().Match(entries, candidates);
        if (generation != replication.RegistryGeneration) replication.BeginNewGeneration(generation); // Discard obsolete mappings.
        replication.BindFromManifest(entries, outcome, localComponents);
        replication.FreezeUnboundCharacters(localComponents); // Prevent independent simulation of unbound characters.
        // Convert bound non-player characters to visual proxies on guests.
        foreach (var pair in replication.EntitySnapshot())
        {
            try
            {
                var adapter = replication.Adapters.Resolve(pair.Value);
                if (adapter is DarkwoodMultiplayerFramework.DarkwoodAdapter.World.CharacterStateAdapter && pair.Value is Character) adapter.EnterClientProxyMode(pair.Value);
            }
            catch (Exception) { }
        }
        lastBindingGeneration = generation;
        log?.LogInfo($"[SYNC] binding host={entries.Length} bound={outcome.Bound} missing={outcome.Missing.Count} ambiguous={outcome.Ambiguous.Count} generation={generation}");
        log?.LogInfo($"[BINDDIAG] {outcome.Diagnostics.Summary()}");
        if (outcome.Missing.Count > 0) log?.LogWarning($"[SYNC] First 20 missing bindings: {string.Join(" | ", outcome.MissingDetails.ToArray())}");
        if (outcome.Ambiguous.Count > 0) log?.LogWarning($"[SYNC] First 20 ambiguous bindings: {string.Join(" | ", outcome.AmbiguousDetails.ToArray())}");
    }

    private void RetrySnapshotAcknowledgement()
    {
        if(!SaveState.ShouldRetrySnapshotAck(Time.realtimeSinceStartup))return;
        SendSnapshotAcknowledgement();
    }

    private void SendSnapshotAcknowledgement()
    {
        if(SaveState.LastSnapshotApplied==null||clientSession==null)return;
        SaveState.RecordSnapshotAckSent(Time.realtimeSinceStartup);
        clientSession.Send(ProtocolMessageType.WorldSnapshotApplied,ReplicationProtocolCodec.Encode(SaveState.LastSnapshotApplied.Value));
        SaveState.SetProgress(MultiplayerText.Format($"World ready, waiting for host ({SaveState.SnapshotAckRetryCount})"));
        if(SaveState.SnapshotAckRetryCount>1)log?.LogWarning($"Host has not confirmed readiness. Resending snapshot acknowledgement, attempt {SaveState.SnapshotAckRetryCount}.");
    }

    public bool TryRequestPickup(Item item)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||item==null)return false;
        if(!replication.TryGetId(item,out var id)||!replication.TryGetState(id,out var state)){log?.LogWarning("Pickup was not sent because the target has no registered EntityId.");return true;}
        // Include the actual item type and amount for host validation.
        string pickupType=string.Empty; int pickupAmount=1;
        try { var inv=DarkwoodDroppedItemAccessor.GetInventory(item); if(inv!=null&&inv.slots!=null&&inv.slots.Count>0&&!InvItemClass.isNull(inv.slots[0].invItem)){pickupType=inv.slots[0].invItem.type??string.Empty;pickupAmount=Math.Max(1,inv.slots[0].invItem.amount);} } catch (Exception) { }
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.Pickup,id.Value,id.IsPersistent,state.Revision,ReplicationProtocolCodec.Encode(new PickupPayload(pickupType,pickupAmount)));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"Pickup request {request.RequestId} sent for {id} revision {state.Revision}.");
        return true;
    }

    public bool TryRequestMeleeAttack(Player player,bool special)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||player==null)return false;
        if(InvItemClass.isNull(player.currentItem))return false;
        var item=player.currentItem;
        var hotbar=TryFindItemSlot(player.Hotbar,item,out var slotIndex);
        if(!hotbar&&!TryFindItemSlot(player.Inventory,item,out slotIndex)){log?.LogWarning("Melee attack was not sent because the active item has no inventory slot.");return false;}
        // Darkwood fires melee hits along transform.up; send the horizontal aim direction.
        var aim=player.transform.up;var pos=player.transform.position;
        var payload=ReplicationProtocolCodec.Encode(new AttackPayload(special?(byte)2:(byte)1,hotbar,slotIndex,aim.x,aim.z,pos.x,pos.z));
        // Equipment can be crafted or moved locally since the last transaction.
        MarkContainerOrInventoryChangedEx(player.Hotbar);
        nextDirtyReportAt = 0f;
        TickDirtyReport();
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.Attack,0,false,0,payload);
        pendingActions[request.RequestId]=request;
        pendingWeapons[request.RequestId] = item;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"Melee attack request {request.RequestId} sent: {(special?"special":"normal")}, {(hotbar?"hotbar":"backpack")} slot {slotIndex}.");
        return true;
    }

    private static bool TryFindItemSlot(Inventory inventory,InvItemClass item,out int slotIndex)
    {
        slotIndex=-1;
        if(inventory?.slots==null||InvItemClass.isNull(item))return false;
        for(var i=0;i<inventory.slots.Count;i++)
        {
            var slot=inventory.slots[i];
            if(slot!=null&&!InvItemClass.isNull(slot.invItem)&&ReferenceEquals(slot.invItem,item)){slotIndex=i;return true;}
        }
        return false;
    }

    public bool TryRequestDoorToggle(Door door, bool thump=false)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||door==null)return false;
        if(!replication.TryGetId(door,out var id)){log?.LogWarning("Door toggle was not sent because the door has no registered EntityId.");return false;}
        ulong expectedRevision=0;
        if(replication.TryGetState(id,out var state))expectedRevision=state.Revision;
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.DoorInteract,id.Value,id.IsPersistent,expectedRevision,ReplicationProtocolCodec.Encode(new InteractPayload(thump ? 3 : door.opened ? 2 : 1)));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"Door interact request {request.RequestId} sent for {id}, revision {expectedRevision}.");
        return true;
    }

    public bool TryRequestWindowBarricade(Window window,int destHealth)
    {
        if(clientSession?.Session.Lifecycle.State!=ConnectionState.Ready||window==null)return false;
        if(!replication.TryGetId(window,out var id)){log?.LogWarning("Window barricade was not sent because the window has no registered EntityId.");return false;}
        ulong expectedRevision=0;
        if(replication.TryGetState(id,out var state))expectedRevision=state.Revision;
        var request=new ActionRequestMessage(Guid.NewGuid(),clientSession.PeerId,ActionKindWire.WindowInteract,id.Value,id.IsPersistent,expectedRevision,ReplicationProtocolCodec.Encode(new InteractPayload(destHealth)));
        pendingActions[request.RequestId]=request;
        clientSession.Send(ProtocolMessageType.ActionRequest,ReplicationProtocolCodec.Encode(request));
        log?.LogInfo($"Window barricade request {request.RequestId} sent for {id}, destHealth {destHealth}, revision {expectedRevision}.");
        return true;
    }
}

