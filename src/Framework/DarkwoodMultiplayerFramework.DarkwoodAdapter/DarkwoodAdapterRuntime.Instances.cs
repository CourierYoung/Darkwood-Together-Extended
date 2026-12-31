using System;
using System.Collections;
using System.Linq;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    private readonly InstanceEntry entry = new();
    private readonly PendingStoveDream earnedDream = new();
    private InstanceMessage entryStatus;
    private int clientRound = 1;
    private float entryDeadline, startAfter;
    private bool replayEntry;
    private string startingDream = "", startingOutside = "";
    private Transform? entrySource;
#if !TOGETHER
    private GUIStyle? countStyle;
#endif

    private int ConnectedGuests => hostSession?.ReadyPeerCount ?? 0;
    private bool PartyActive => IsMultiplayerActive && State == ConnectionState.Ready && HostWorldLoaded &&
        (IsLiveClient || (IsHost && ConnectedGuests > 0)) && !quitting && !DarkwoodDownedPatch.AllDowned;

    internal bool IsPartyLocation => PartyActive;
    private static string StoveKey()
    {
        var oven = Player.Instance.experienceMachine;
        if (oven == null) return "";
        var p = oven.transform.position;
        return $"stove:{Mathf.RoundToInt(p.x)}:{Mathf.RoundToInt(p.z)}";
    }

    internal bool VisitStove()
    {
        if (!PartyActive || replayEntry) return true;
        var key = StoveKey();
        if (key.Length == 0) return true;
#if TOGETHER
        DarkwoodTogether.Fix.TouchOven(key);
        return true;
#else
        var joiningDream = entryStatus.Entrance == key && entryStatus.Destination.Length != 0;
        var retry = earnedDream.Retry(key);
        VoteEntry(key, joiningDream ? "" : retry);
        // The first cook must still earn the level. After a dream is earned the
        // same oven becomes the confirmation point, without charging other players.
        return !joiningDream && retry.Length == 0;
#endif
    }

    internal bool VisitTransition(DreamTransition transition)
    {
        if (!PartyActive || replayEntry) return true;
        var d = Singleton<Dreams>.Instance;
        if (d == null || d.startTransition != transition || d.dreaming || d.switchingDream || transition.isCutsceneTransition) return true;
        var name = transition.dreamToTransitionTo;
        var stove = Singleton<SkillsMenu>.Instance?.opened == true ? StoveKey() : "";
        var target = string.IsNullOrEmpty(name) ? "random" : name;
#if TOGETHER
        if (Singleton<SkillsMenu>.Instance?.opened == true && DarkwoodTogether.Fix.EarnDream(stove))
        {
            transition.dreamToTransitionTo = "";
            d.wantToDream = false;
            global::Core.forbidInputs = false;
            return false;
        }
#endif
        if (stove.Length > 0) earnedDream.Remember(stove, target);
        VoteEntry(stove.Length > 0 ? stove : "movie:" + target, target);
        transition.dreamToTransitionTo = "";
        d.wantToDream = false;
        global::Core.forbidInputs = false;
        return false;
    }

    internal bool VisitDream(Dreams d, string name, int dreamId)
    {
        if (!PartyActive || replayEntry || d.loadingSaveGameInDream || d.switchingDream || dreamId != 0) return true;
        if (d.dreaming || d.dreamPrepared) return false;
        var target = string.IsNullOrEmpty(name) ? "random" : name;
        if (startingDream == target) return true;
        VoteEntry("dream:" + target, target);
        d.wantToDream = false;
        global::Core.forbidInputs = false;
        return false;
    }

    internal bool VisitOutside(string location, Transform? source)
    {
        if (!PartyActive || replayEntry || replication.ApplyingRemote || Singleton<Dreams>.Instance?.dreamPrepared == true)
            return true;
        if (string.IsNullOrEmpty(location) || startingOutside.Length != 0) return false;
        entrySource = source;
        VoteEntry("outside:" + location, location);
        return false;
    }

    internal bool ReplayingEntry => replayEntry;
    private void VoteEntry(string entrance, string destination)
    {
        if (DarkwoodDownedPatch.LocalDowned || startingDream.Length != 0 || startingOutside.Length != 0) return;
        var m = new InstanceMessage(InstanceOp.Vote, IsHost ? worldEpoch : lastBindingGeneration,
            IsHost ? entry.Round : clientRound, entrance, destination);
        if (IsHost) AcceptEntryVote(0, m);
        else
        {
#if TOGETHER
            DarkwoodTogether.Fix.ReportEntrance();
#endif
            clientSession?.Send(ProtocolMessageType.InstanceVote, m.Encode());
        }
    }

    private void AcceptEntryVote(int peer, InstanceMessage m)
    {
        if (m.Op == InstanceOp.Restored)
        {
            if (IsHost && readyPeers.Contains(peer) && m.Epoch == worldEpoch && m.Round == entry.Round)
            {
                Players.FinishDream(peer);
                log?.LogInfo($"[INSTANCE] restored inventory peer={peer}");
            }
            return;
        }
        if (m.Op == InstanceOp.Loaded)
        {
            if (IsHost && readyPeers.Contains(peer) && m.Epoch == worldEpoch && m.Round == entry.Round)
                loadedLocations[peer] = m.Destination;
            return;
        }
        if (!PartyActive || !IsHost || m.Op != InstanceOp.Vote || m.Epoch != worldEpoch ||
            m.Round != entry.Round || (peer != 0 && !readyPeers.Contains(peer)) || Combat.IsDown(peer) ||
            startingDream.Length != 0 || startingOutside.Length != 0) return;
        if (m.Entrance.StartsWith("stove:", StringComparison.Ordinal))
        {
            if (m.Destination != "" && m.Destination != "random" && m.Destination != "dream_bunker_underground_01") return;
        }
        else if (m.Destination.Length == 0 || (m.Entrance != "dream:" + m.Destination &&
                 m.Entrance != "movie:" + m.Destination && m.Entrance != "outside:" + m.Destination)) return;
#if TOGETHER
        if (m.Entrance.StartsWith("stove:", StringComparison.Ordinal) || !DarkwoodTogether.Fix.TrackEntrance(peer, m.Round)) return;
#endif
        if (!entry.Vote(m.Round, peer, m.Entrance, m.Destination)) return;
        entryDeadline = Time.unscaledTime + 120f;
        PublishEntry();
    }

    private void PublishEntry()
    {
        var m = entry.Waiting
            ? new InstanceMessage(InstanceOp.Waiting, worldEpoch, entry.Round, entry.Entrance, entry.Destination, entry.Count, ConnectedGuests+1)
            : new InstanceMessage(InstanceOp.Reset, worldEpoch, entry.Round, "", "");
        entryStatus = m;
        var data = m.Encode();
        foreach (var id in readyPeers.ToArray()) Queue(id, ProtocolMessageType.InstanceState, data);
        if (entry.Waiting)
            log?.LogInfo($"[INSTANCE] {entry.Entrance} {m.Count}/{m.Total} destination={entry.Destination} round={entry.Round}");
    }

    private void ReceiveEntry(InstanceMessage m)
    {
        if (!IsLiveClient || m.Epoch != lastBindingGeneration || m.Op == InstanceOp.Vote || m.Round < clientRound) return;
        clientRound = m.Round;
        entryStatus = m;
        if (m.Op == InstanceOp.Waiting)
            log?.LogInfo($"[INSTANCE] {m.Entrance} {m.Count}/{m.Total} destination={m.Destination} round={m.Round}");
        if (m.Op == InstanceOp.Enter)
        {
            clientRound++;
            RunEntry(m);
        }
        else if (m.Op == InstanceOp.Reset) entrySource = null;
    }

    private void ResetEntry(bool session)
    {
        entry.Clear();
        entryStatus = default;
        entrySource = null;
#if TOGETHER
        DarkwoodTogether.Fix.ForgetEntrance();
#endif
        if (session)
        {
            loadedLocations.Clear();
            pendingLocation = boundLocation = null;
            earnedDream.Clear();
            replayEntry = false;
            startingDream = startingOutside = "";
            clientRound = 1;
        }
        else PublishEntry();
    }

    private void TickEntry()
    {
        TickLocationBindings();
        if (startingDream.Length != 0 || startingOutside.Length != 0)
        {
            var o = Singleton<OutsideLocations>.Instance;
            if ((o != null && !o.loading && (o.currentLocationName == startingDream && startingDream.Length > 0 ||
                o.currentLocationName == startingOutside && startingOutside.Length > 0)) || Time.unscaledTime > startAfter)
                startingDream = startingOutside = "";
        }
        if (!IsHost || !entry.Waiting) return;
        if (!PartyActive || Time.unscaledTime >= entryDeadline || Combat.IsDown(0) || readyPeers.Any(Combat.IsDown))
        {
            ResetEntry(false);
            return;
        }
#if TOGETHER
        if (!DarkwoodTogether.Fix.EntranceReady(entry.Round)) return;
        // Any participant may initiate. Each remaining attendee is counted only
        // after the host rechecked their current location, health and menu state.
        entry.Vote(entry.Round, 0, entry.Entrance, entry.Destination);
        foreach (var peer in readyPeers) entry.Vote(entry.Round, peer, entry.Entrance, entry.Destination);
#endif
        if (!entry.CanEnter(readyPeers, ConnectedGuests) || !readyPeers.All(Players.IsInventoryBootstrapReady) ||
            global::Core.Paused || Player.Instance.inLevelingMenu || Player.Instance.inMenu()) return;
        // A dream may report completion before its final movie has released
        // the camera and time scale. Do not start a second loading coroutine.
        if (Singleton<Controller>.Instance?.playingCutscene == true ||
            Singleton<Dreams>.Instance?.currentTransition?.isPlaying == true) return;
        var target = entry.Destination;
        var outside = entry.Entrance.StartsWith("outside:", StringComparison.Ordinal);
        if (!outside)
        {
            var dreams = Singleton<Dreams>.Instance;
            if (dreams == null || dreams.dreaming || dreams.dreamPrepared) return;
            if (target == "random")
            {
                if (!dreams.hasUnspawnedRandomPresetForChapter(Singleton<WorldGenerator>.Instance.chapterID))
                {
                    ResetEntry(false);
                    return;
                }
                target = dreams.getPreset().name;
            }
            if (!dreams.allPresets.Any(x => x != null && x.name == target)) { ResetEntry(false); return; }
        }
        if (!Application.CanStreamedLevelBeLoaded(PartyLocationPatch.SceneName(target)))
        {
            log?.LogWarning($"[INSTANCE] unavailable scene {target}, cancelled before loading");
            ResetEntry(false);
            return;
        }
        var m = new InstanceMessage(InstanceOp.Enter, worldEpoch, entry.Round, entry.Entrance, target, entry.Count, readyPeers.Count+1);
        var data = m.Encode();
        entry.Clear();
        entryStatus = default;
        foreach (var peer in readyPeers.ToArray()) Queue(peer, ProtocolMessageType.InstanceState, data);
        RunEntry(m);
    }

#if TOGETHER
    internal bool CanStartJointDream => IsHost && PartyActive && startingDream.Length == 0 && startingOutside.Length == 0 &&
        !entry.Waiting && readyPeers.Count == ConnectedGuests && readyPeers.All(id =>
            Players.IsInventoryBootstrapReady(id) && !Players.InTemporaryInventory(id));

    internal void StartJointDream(int level, string name, System.Collections.Generic.HashSet<int> owners)
    {
        // Tell each client only whether they earned this round. No list of
        // account IDs or names is needed, even for a large group.
        var round = entry.Round;
        var total = readyPeers.Count + 1;
        InstanceMessage Enter(int id) => new(InstanceOp.Enter, worldEpoch, round,
            "stove:group:" + level + (owners.Contains(id) ? ":owner" : ":visit"), name, total, total);
        entry.Clear();
        entryStatus = default;
        foreach (var id in readyPeers.ToArray()) Queue(id, ProtocolMessageType.InstanceState, Enter(id).Encode());
        RunEntry(Enter(0));
    }
#endif

    private void RunEntry(InstanceMessage m)
    {
#if TOGETHER
        DarkwoodTogether.Fix.DismissGatherNotice();
#endif
        log?.LogInfo($"[INSTANCE] starting {m.Destination} ready={m.Count}/{m.Total} round={m.Round}");
        loadedLocations.Clear();
        startAfter = Time.unscaledTime + 120f;
        replayEntry = true;
        try
        {
            if (m.Entrance.StartsWith("outside:", StringComparison.Ordinal))
            {
                startingOutside = m.Destination;
                Singleton<OutsideLocations>.Instance.prepareLocation(m.Destination, entrySource);
                return;
            }
            earnedDream.Entered(m.Entrance, m.Destination);
            if (IsHost) foreach (var peer in readyPeers) Players.BeginDream(peer);
            var d = Singleton<Dreams>.Instance;
            startingDream = m.Destination;
#if TOGETHER
            if (m.Entrance.StartsWith("stove:group:", StringComparison.Ordinal))
                DarkwoodTogether.Fix.BindJointDream(m);
            else
#endif
            if (!IsHost && (m.Entrance.EndsWith(":random", StringComparison.Ordinal) || m.Entrance.StartsWith("stove:", StringComparison.Ordinal)))
                d.presetList.RemoveAll(p => p != null && p.isRandomDream && p.name == m.Destination);
            d.wantToDream = true;
            Player.Instance.halt();
            global::Core.forbidInputs = true;
            if (m.Entrance.StartsWith("dream:", StringComparison.Ordinal))
                d.StartCoroutine(d.prepareDream(m.Destination));
            else
            {
                d.startTransition.dreamToTransitionTo = m.Destination;
                d.startTransition.transition();
            }
        }
        finally { replayEntry = false; entrySource = null; }
    }

    internal void FinishLocalDream(Dreams dreams)
    {
        if (!IsLiveClient || dreams.dreaming || dreams.dreamPrepared || dreams.switchingDream) return;
        // The vanilla routine has now moved the original inventory slots back.
        // Commit it before allowing the host to write the persistent guest profile.
        var state = DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
        var rev = NextLocalInventoryRevision(LocalPeerId);
        clientSession!.Send(ProtocolMessageType.InventoryCommit, ReplicationProtocolCodec.Encode(
            new InventoryCommitMessage(LocalPeerId, rev, state.Backpack, state.Hotbar)));
        clientSession.Send(ProtocolMessageType.InstanceVote, new InstanceMessage(InstanceOp.Restored,
            lastBindingGeneration, clientRound, "restored", "").Encode());
        log?.LogInfo($"[INSTANCE] sent restored inventory rev={rev}");
    }

#if !TOGETHER
    private void OnGUI()
    {
        if (entryStatus.Op != InstanceOp.Waiting || Event.current.type != EventType.Repaint) return;
        var k = Mathf.Clamp(Screen.height/900f, .85f, 1.6f);
        var rect = new Rect((Screen.width - 78f*k)*.5f, 18f*k, 78f*k, 32f*k);
        countStyle ??= new GUIStyle(GUI.skin.label) { alignment=TextAnchor.MiddleCenter, fontStyle=FontStyle.Bold };
        countStyle.normal.textColor = Color.white;
        countStyle.fontSize = Mathf.RoundToInt(20f*k);
        var color = GUI.color;
        var depth = GUI.depth;
        try
        {
            GUI.depth = -120;
            GUI.color = new Color(0,0,0,.85f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(rect, $"{entryStatus.Count}/{entryStatus.Total}", countStyle);
        }
        finally { GUI.color=color; GUI.depth=depth; }
    }
#endif
}

[HarmonyPatch(typeof(LevelingMenu), nameof(LevelingMenu.show))]
internal static class PartyStovePatch
{
    private static bool Prefix() => DarkwoodAdapterRuntime.Instance?.VisitStove() != false;
}

[HarmonyPatch(typeof(DreamTransition), nameof(DreamTransition.transition))]
internal static class PartyDreamTransitionPatch
{
    private static bool Prefix(DreamTransition __instance) => DarkwoodAdapterRuntime.Instance?.VisitTransition(__instance) != false;
}

[HarmonyPatch(typeof(Dreams), nameof(Dreams.prepareDream))]
internal static class PartyDreamPreparePatch
{
    private static bool Prefix(Dreams __instance, string presetName, int dreamId, ref IEnumerator __result)
    {
        if (DarkwoodAdapterRuntime.Instance?.VisitDream(__instance, presetName, dreamId) != false) return true;
        __result = WaitForParty();
        return false;
    }
    private static IEnumerator WaitForParty() { yield break; }
}

[HarmonyPatch(typeof(OutsideLocations), nameof(OutsideLocations.prepareLocation))]
internal static class PartyOutsidePatch
{
    private static bool Prefix(string locationName, Transform _objectThatTransportedMe)
        => DarkwoodAdapterRuntime.Instance?.VisitOutside(locationName, _objectThatTransportedMe) != false;
}
