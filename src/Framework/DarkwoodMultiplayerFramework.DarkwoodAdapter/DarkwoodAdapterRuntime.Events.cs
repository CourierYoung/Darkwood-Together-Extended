using System;
using System.Collections.Generic;
using System.Reflection;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

// Host broadcasts for world events, flags, time and weather.
// Presentation events carry one-shot effects such as speech, discoveries and map markers.

public static class PresentationKinds
{
    // Event kinds share the same wire format.
    public const byte CharacterMessage = 1;      // Single line with an optional character anchor.
    public const byte LocationDiscovered = 2;    // Target: trueLocationName
    public const byte OutsideLocationEntered = 3;// Target: locationName
    public const byte OutsideLocationReturned = 4;// Data: "b,b"
    public const byte MapMarkerShown = 5;        // Target: elementName
    public const byte ExplodeActivate = 10;      // World coordinates identify the explosive to replay.
}

public sealed partial class DarkwoodAdapterRuntime
{
    // Host broadcast helpers.
    private void QueueToReadyPeers(ProtocolMessageType type, byte[] payload)
    {
        foreach (var rp in ReadyPeersSnapshot) Queue(rp, type, payload);
    }

    /// <summary>Relay a one-shot presentation event to clients.</summary>
    public void BroadcastPresentation(byte kind, string target, string data)
    {
        if (!Session.IsHost || quitting) return;
        var p = ReplicationProtocolCodec.Encode(new PresentationEventMessage(kind, target ?? string.Empty, data ?? string.Empty));
        QueueToReadyPeers(ProtocolMessageType.PresentationEvent, p);
        log?.LogInfo($"[EVENT] presentation kind={kind} target={target} data={data} → peers={ReadyPeersSnapshot.Length}");
    }

    /// <summary>Forward a world event raised by the host game.</summary>
    public void BroadcastWorldEventFired(string eventName)
    {
        if (!Session.IsHost || quitting || string.IsNullOrEmpty(eventName)) return;
        var payload = ReplicationProtocolCodec.Encode(new WorldEventFiredMessage(eventName, string.Empty, serverTick));
        JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.WorldEvent, payload);
        QueueToReadyPeers(ProtocolMessageType.WorldEventFired, payload);
        log?.LogInfo($"[EVENT] worldEvent fired={eventName} → peers={ReadyPeersSnapshot.Length}");
    }

    /// <summary>Send the final flag value after the native update.</summary>
    public void BroadcastFlagChanged(string flagName, bool value)
    {
        if (!Session.IsHost || quitting || string.IsNullOrEmpty(flagName)) return;
        var payload = ReplicationProtocolCodec.Encode(new FlagBoolChangedMessage(flagName, value));
        JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.Flag, payload);
        QueueToReadyPeers(ProtocolMessageType.FlagBoolChanged, payload);
        log?.LogInfo($"[EVENT] flag bool {flagName}={value} → peers={ReadyPeersSnapshot.Length}");
    }
    public void BroadcastFlagChanged(string flagName, int value)
    {
        if (!Session.IsHost || quitting || string.IsNullOrEmpty(flagName)) return;
        var payload = ReplicationProtocolCodec.Encode(new FlagIntChangedMessage(flagName, value));
        JoinRecordOrdered(JoinCatchUpBuffer.EntryKind.FlagInt, payload);
        QueueToReadyPeers(ProtocolMessageType.FlagIntChanged, payload);
        log?.LogInfo($"[EVENT] flag int {flagName}={value} → peers={ReadyPeersSnapshot.Length}");
    }

    /// <summary>Publish time periodically and on transitions.</summary>
    public void BroadcastClockState()
    {
        if (!Session.IsHost || quitting) return;
        try
        {
            var c = Singleton<global::Controller>.Instance;
            if (c == null) return;
            QueueToReadyPeers(ProtocolMessageType.ClockState, ReplicationProtocolCodec.Encode(new ClockStateMessage(c.CurrentTime, c.day, !c.DoUpdateTime)));
        }
        catch (Exception error) { log?.LogWarning($"[EVENT] Clock heartbeat failed: {error.Message}"); }
    }

    /// <summary>Publish rain and fog every five seconds.</summary>
    public void BroadcastRainState()
    {
        if (!Session.IsHost || quitting) return;
        try
        {
            var r = Singleton<global::Rain>.Instance;
            if (r == null) return;
            QueueToReadyPeers(ProtocolMessageType.RainState, ReplicationProtocolCodec.Encode(new RainStateMessage(r.rainToday, r.timeToStart)));
        }
        catch (Exception error) { log?.LogWarning($"[EVENT] Rain heartbeat failed: {error.Message}"); }
    }

    // Host story hooks.
    internal static bool IsHostStoryReady()
    {
        var r = Instance;
        return r != null && r.Session.IsHost && !r.quitting && r.State == ConnectionState.Ready;
    }

    // Only the host sends periodic updates and immediate transitions.
    private float nextStoryHeartbeatAt;
    private int lastStoryDay = -1;
    private bool lastStoryTimeWalking = true;
    public void TickStoryHeartbeat()
    {
        if (!Session.IsHost || quitting || readyPeers.Count == 0) return;
        var c = Singleton<global::Controller>.Instance;
        if (c == null) return;
        var walking = c.DoUpdateTime;
        bool immediate = false;
        if (c.day != lastStoryDay) { lastStoryDay = c.day; immediate = true; }
        if (walking != lastStoryTimeWalking) { lastStoryTimeWalking = walking; immediate = true; } // Clock resumed or stopped.
        if (Time.unscaledTime < nextStoryHeartbeatAt && !immediate) return;
        nextStoryHeartbeatAt = Time.unscaledTime + 5f;
        try { BroadcastClockState(); } catch (Exception error) { log?.LogWarning($"[EVENT] Clock broadcast failed: {error.Message}"); }
        try { BroadcastRainState(); } catch (Exception error) { log?.LogWarning($"[EVENT] Rain broadcast failed: {error.Message}"); }
    }

    // Replay native events while suppressing outbound notifications.
    private void ClientApplyWorldEventFired(WorldEventFiredMessage m, bool catchUp = false)
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != (catchUp ? ConnectionState.ApplyingSnapshot : ConnectionState.Ready))
        {
            if (catchUp) throw new InvalidOperationException("unexpected story replay phase");
            return;
        }
        try
        {
            var e = Singleton<Events>.Instance;
            if (e == null) { if (catchUp) throw new InvalidOperationException("Events unavailable"); log?.LogWarning($"[EVENT] No Events instance on client. Discarding world event {m.EventName}."); return; }
            replication.BeginRemoteApply();
            try { e.fireWorldEvent(m.EventName); }
            finally { replication.EndRemoteApply(); }
            log?.LogInfo($"[EVENT] Client replayed world event {m.EventName}.");
        }
        catch (Exception error) { if (catchUp) throw; log?.LogWarning($"[EVENT] Client world event replay failed: {error.Message}"); }
    }
    private void ClientApplyFlag(FlagBoolChangedMessage m, bool catchUp = false)
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != (catchUp ? ConnectionState.ApplyingSnapshot : ConnectionState.Ready))
        {
            if (catchUp) throw new InvalidOperationException("unexpected story replay phase");
            return;
        }
        try
        {
            var f = Singleton<Flags>.Instance;
            if (f == null) { if (catchUp) throw new InvalidOperationException("Flags unavailable"); return; }
            replication.BeginRemoteApply();
            try { f.setFlag(m.Flag, m.Value); }
            finally { replication.EndRemoteApply(); }
            log?.LogInfo($"[EVENT] Client applied boolean flag {m.Flag}={m.Value}");
        }
        catch (Exception error) { if (catchUp) throw; log?.LogWarning($"[EVENT] Client flag replay failed: {error.Message}"); }
    }
    private void ClientApplyFlag(FlagIntChangedMessage m, bool catchUp = false)
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != (catchUp ? ConnectionState.ApplyingSnapshot : ConnectionState.Ready))
        {
            if (catchUp) throw new InvalidOperationException("unexpected story replay phase");
            return;
        }
        try
        {
            var f = Singleton<Flags>.Instance;
            if (f == null) { if (catchUp) throw new InvalidOperationException("Flags unavailable"); return; }
            replication.BeginRemoteApply();
            try { f.setFlag(m.Flag, m.Value); }
            finally { replication.EndRemoteApply(); }
            log?.LogInfo($"[EVENT] Client applied integer flag {m.Flag}={m.Value}");
        }
        catch (Exception error) { if (catchUp) throw; log?.LogWarning($"[EVENT] Client flag replay failed: {error.Message}"); }
    }
    private void ClientApplyClock(ClockStateMessage m)
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != ConnectionState.Ready) return;
        try
        {
            var c = Singleton<global::Controller>.Instance;
            if (c == null) return;
#if TOGETHER
            // refreshTime at dawn already calls startDay, which increments day,
            // refreshes the merchant and recharges skills. Do that exactly once.
            // Never roll an early client back across a morning boundary.
            if (m.Day < c.day || m.Day < 0 || !(m.HourOfDay >= 0 && m.HourOfDay < 1440)) return;
            int minute = (int)m.HourOfDay;
            int dawn = (int)c.dayTime;
            bool changed = m.Day > c.day;
            bool morning = minute == dawn + 1 && (changed || c.CurrentTime == dawn);
            if (changed || morning)
            {
                c.day = changed && minute == dawn ? m.Day - 1 : m.Day;
                c.CurrentTime = minute;
                try { c.refreshTime(false); }
                finally { c.day = m.Day; }
            }
            else if (Math.Abs(c.CurrentTime - minute) > 2 || (m.Paused && c.CurrentTime != minute))
            {
                c.CurrentTime = minute;
                c.refreshTimeNoLogic();
            }
#else
            if (m.Day > c.day)
            {
                c.day = m.Day;
                c.CurrentTime = (int)m.HourOfDay;
                try { c.refreshTime(false); } catch (Exception) { }
            }
            else if (Math.Abs(c.CurrentTime - m.HourOfDay) > 2f)
                c.CurrentTime = (int)m.HourOfDay;
#endif
            var wantWalking = !m.Paused;
            if (c.DoUpdateTime != wantWalking)
            {
                try { c.DoUpdateTime = wantWalking; } catch (Exception) { }
            }
            log?.LogInfo($"[EVENT] Client applied clock day={m.Day} hour={m.HourOfDay:F1} paused={m.Paused}");
        }
        catch (Exception error) { log?.LogWarning($"[EVENT] Client clock replay failed: {error.Message}"); }
    }
    private void ClientApplyRain(RainStateMessage m)
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != ConnectionState.Ready) return;
        try
        {
            var r = Singleton<global::Rain>.Instance;
            if (r == null) return;
            r.rainToday = m.Active;
            r.timeToStart = m.Intensity;
            log?.LogInfo($"[EVENT] Client applied rain active={m.Active} timeToStart={m.Intensity}");
        }
        catch (Exception error) { log?.LogWarning($"[EVENT] Client rain replay failed: {error.Message}"); }
    }
    private void ClientApplyPresentation(PresentationEventMessage m)
    {
        if (!IsClient || clientSession?.Session.Lifecycle.State != ConnectionState.Ready) return;
        ClientReplayPresentation(m); // See DarkwoodAdapterRuntime.Presentation.cs.
    }
}

/// <summary>Capture native world events.</summary>
[HarmonyPatch]
internal static class DarkwoodWorldEventHook
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Events), "fireWorldEvent", new[] { typeof(string) });
#if TOGETHER
    private static bool Prefix(Events __instance, string type, out bool __state)
        => __state = DarkwoodTogether.Fix.AllowStoryEvent(__instance, type);

    private static void Postfix(string type, bool __state)
    {
        if (!__state || !DarkwoodAdapterRuntime.IsHostStoryReady()) return;
#else
    private static void Postfix(string type)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
#endif
        try { DarkwoodAdapterRuntime.Instance?.BroadcastWorldEventFired(type); }
        catch (Exception) { }
    }
}

/// <summary>Capture effective changes from both setFlag overloads.</summary>
[HarmonyPatch]
internal static class DarkwoodFlagHookBool
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Flags), "setFlag", new[] { typeof(string), typeof(bool) });
    // Harmony binds these parameters by their original names.
    private static void Postfix(string flagName)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
        try
        {
            var f = Singleton<Flags>.Instance;
            if (f == null) return;
            DarkwoodAdapterRuntime.Instance?.BroadcastFlagChanged(flagName, f.isFlagTrue(flagName, 0, (global::EqualsEnum)30));
        }
        catch (Exception) { }
    }
}

[HarmonyPatch]
internal static class DarkwoodFlagHookInt
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Flags), "setFlag", new[] { typeof(string), typeof(int) });
    private static void Postfix(string flagName)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
        try
        {
            var f = Singleton<Flags>.Instance;
            if (f == null) return;
            DarkwoodAdapterRuntime.Instance?.BroadcastFlagChanged(flagName, f.getFlagInt(flagName));
        }
        catch (Exception) { }
    }
}
