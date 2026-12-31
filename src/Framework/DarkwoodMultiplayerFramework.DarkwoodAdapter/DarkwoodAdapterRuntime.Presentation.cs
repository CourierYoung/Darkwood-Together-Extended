using System;
using System.Collections.Generic;
using System.Reflection;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

// Relay one-shot world and discovery effects from the host.

public sealed partial class DarkwoodAdapterRuntime
{
    private void ClientReplayPresentation(PresentationEventMessage m)
    {
        try
        {
            switch (m.Kind)
            {
                case PresentationKinds.CharacterMessage: ReplayCharacterMessage(m); break;
                case PresentationKinds.LocationDiscovered: ReplayLocationDiscovered(m); break;
                case PresentationKinds.OutsideLocationEntered: ReplayOutsideEntered(m); break;
                case PresentationKinds.OutsideLocationReturned: ReplayOutsideReturned(m); break;
                case PresentationKinds.MapMarkerShown: ReplayMapMarker(m); break;
                case PresentationKinds.ExplodeActivate: ReplayExplode(m); break;
                default:
                    log?.LogInfo($"[EVENT] No handler for presentation kind={m.Kind} target={m.Target} data={m.Data}");
                    break;
            }
        }
        catch (Exception error) { log?.LogWarning($"[EVENT] Presentation replay failed for kind={m.Kind}: {error.Message}"); }
    }

    // Resolve the speaker anchor and replay one line of dialogue.
    private void ReplayCharacterMessage(PresentationEventMessage m)
    {
        Transform anchor = ResolveTextAnchor(m.Target);
        if (anchor == null && !string.IsNullOrEmpty(m.Target))
        {
            log?.LogInfo($"[EVENT] Speaker anchor {m.Target} not loaded. Skipping line.");
            return;
        }
        replication.BeginRemoteApply();
        try { global::Core.displayMessage(m.Data, anchor, 3f, false); }
        finally { replication.EndRemoteApply(); }
        log?.LogInfo($"[EVENT] Client replayed speech target={m.Target} text={m.Data}");
    }

    private Transform ResolveTextAnchor(string target)
    {
        if (string.IsNullOrEmpty(target)) return null;
        var parts = target.Split('|');
        if (parts.Length < 3) return null;
        var name = parts[0];
        if (!float.TryParse(parts[1], out var x) || !float.TryParse(parts[2], out var z)) return null;
        Transform best = null; float bestDist = float.MaxValue;
        foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>(true))
        {
            if (t == null || t.gameObject == null) continue;
            if (!string.Equals(t.name, name, StringComparison.Ordinal)) continue;
            var d = Vector3.Distance(t.position, new Vector3(x, 0f, z));
            if (d < bestDist) { bestDist = d; best = t; }
        }
        return bestDist <= 40f ? best : null;
    }

    private void ReplayLocationDiscovered(PresentationEventMessage m)
    {
        if (string.IsNullOrEmpty(m.Target)) return;
        var wg = Singleton<global::WorldGenerator>.Instance;
        if (wg == null) return;
        var loc = wg.getLocation(m.Target);
        if (loc == null) { log?.LogInfo($"[EVENT] Location {m.Target} not loaded. Skipping discovery."); return; }
        replication.BeginRemoteApply();
        try { loc.discoverMe(true, false, false); }
        finally { replication.EndRemoteApply(); }
        log?.LogInfo($"[EVENT] Client discovered location {m.Target}.");
    }

    private void ReplayOutsideEntered(PresentationEventMessage m)
    {
        if (string.IsNullOrEmpty(m.Target)) return;
        var o = Singleton<global::OutsideLocations>.Instance;
        if (o == null) return;
        replication.BeginRemoteApply();
        try { o.prepareLocation(m.Target, null); }
        finally { replication.EndRemoteApply(); }
        log?.LogInfo($"[EVENT] Client entered outside scene {m.Target}.");
    }

    private void ReplayOutsideReturned(PresentationEventMessage m)
    {
        var o = Singleton<global::OutsideLocations>.Instance;
        if (o == null) return;
        var p = m.Data.Split('|');
        var a = p.Length > 0 && p[0] == "1"; var b = p.Length > 1 && p[1] == "1";
        replication.BeginRemoteApply();
        try { o.returnToWorld(a, b); }
        finally { replication.EndRemoteApply(); }
        log?.LogInfo($"[EVENT] Client returned from outside scene tween={b}");
    }

    private void ReplayMapMarker(PresentationEventMessage m)
    {
        if (string.IsNullOrEmpty(m.Target)) return;
        var map = Singleton<global::Map>.Instance;
        if (map == null) return;
        var el = map.getElement(m.Target);
        if (el == null) { log?.LogInfo($"[EVENT] Map element {m.Target} not found. Skipping marker."); return; }
        replication.BeginRemoteApply();
        try { map.showElement(el); }
        finally { replication.EndRemoteApply(); }
        log?.LogInfo($"[EVENT] Client revealed map marker {m.Target}.");
    }

    // Find the explosive within four metres. Suppress damage, force and status effects during replay.
    private void ReplayExplode(PresentationEventMessage m)
    {
        if (!TryParseVec3(m.Data, out var pos)) return;
        Explodes target = null; float best = float.MaxValue;
        foreach (var e in UnityEngine.Object.FindObjectsOfType<Explodes>(true))
        {
            if (e == null || e.gameObject == null) continue;
            var d = Vector3.Distance(e.transform.position, pos);
            if (d < best) { best = d; target = e; }
        }
        if (target == null || best > 4f) { log?.LogInfo($"[EVENT] No active explosive at {pos}. Skipping replay."); return; }
        replication.BeginRemoteApply();
        try
        {
            target.damage = 0f; target.affectsPlayer = false; target.force = 0f; target.hasEffect = false;
            target.onActivate();
        }
        finally { replication.EndRemoteApply(); }
        log?.LogInfo($"[EVENT] Client replayed explosion at {pos} without gameplay effects.");
    }

    private static bool TryParseVec3(string s, out Vector3 v)
    {
        v = Vector3.zero;
        if (string.IsNullOrEmpty(s)) return false;
        var p = s.Split('|');
        if (p.Length < 3) return false;
        return float.TryParse(p[0], out v.x) && float.TryParse(p[1], out v.y) && float.TryParse(p[2], out v.z);
    }
}

// Only a host with a ready story state can publish these events.

/// <summary>Capture explosive activation.</summary>
[HarmonyPatch]
internal static class DarkwoodExplodeHook
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Explodes), "onActivate", Type.EmptyTypes);
    private static void Postfix(Explodes __instance)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
        try
        {
            var p = __instance != null && __instance.transform != null ? __instance.transform.position : Vector3.zero;
            DarkwoodAdapterRuntime.Instance?.BroadcastPresentation(PresentationKinds.ExplodeActivate, string.Empty, $"{p.x}|{p.y}|{p.z}");
        }
        catch (Exception) { }
    }
}

/// <summary>Capture location discovery.</summary>
[HarmonyPatch]
internal static class DarkwoodLocationDiscoverHook
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(global::Location), "discoverMe", new[] { typeof(bool), typeof(bool), typeof(bool) });
    private static void Postfix(global::Location __instance)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
        try
        {
            var trueName = global::Core.getTrueLocationName(__instance.gameObject.name);
            if (!string.IsNullOrEmpty(trueName))
                DarkwoodAdapterRuntime.Instance?.BroadcastPresentation(PresentationKinds.LocationDiscovered, trueName, string.Empty);
        }
        catch (Exception) { }
    }
}

/// <summary>Capture entry into an outside location.</summary>
[HarmonyPatch]
internal static class DarkwoodOutsideEnterHook
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(global::OutsideLocations), "prepareLocation", new[] { typeof(string), typeof(Transform) });
    private static void Postfix(string locationName, bool __runOriginal)
    {
        if (!__runOriginal || !DarkwoodAdapterRuntime.IsHostStoryReady() || DarkwoodAdapterRuntime.Instance?.ReplayingEntry == true) return;
        try
        {
            var dreams = Singleton<global::Dreams>.Instance;
            if (dreams != null && dreams.dreamPrepared) return; // Dream entries have a separate flow command.
            if (!string.IsNullOrEmpty(locationName))
                DarkwoodAdapterRuntime.Instance?.BroadcastPresentation(PresentationKinds.OutsideLocationEntered, locationName, string.Empty);
        }
        catch (Exception) { }
    }
}

[HarmonyPatch]
internal static class DarkwoodOutsideReturnHook
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(global::OutsideLocations), "returnToWorld", new[] { typeof(bool), typeof(bool) });
    private static void Postfix(bool teleportToPositionCopy, bool tweenScreens)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
        try
        {
            DarkwoodAdapterRuntime.Instance?.BroadcastPresentation(PresentationKinds.OutsideLocationReturned, string.Empty, $"{(teleportToPositionCopy ? 1 : 0)}|{(tweenScreens ? 1 : 0)}");
        }
        catch (Exception) { }
    }
}

/// <summary>Capture map marker reveals.</summary>
[HarmonyPatch]
internal static class DarkwoodMapMarkerHook
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(global::Map), "showElement", new[] { typeof(global::MapElement) });
    private static void Postfix(global::MapElement element)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
#if TOGETHER
        if (element != null && element.isDeathDrop) return;
#endif
        try
        {
            if (element != null && !string.IsNullOrEmpty(element.elementName))
                DarkwoodAdapterRuntime.Instance?.BroadcastPresentation(PresentationKinds.MapMarkerShown, element.elementName, string.Empty);
        }
        catch (Exception) { }
    }
}

/// <summary>Relay speech from NPCs, enemies and world objects.</summary>
[HarmonyPatch]
internal static class DarkwoodDisplayMessageHook
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(global::Core), "displayMessage", new[] { typeof(string), typeof(Transform), typeof(float), typeof(bool) });
    // Match the native displayMessage overload to bind the correct speaker.
    private static void Postfix(string message, Transform destTransform)
    {
        if (!DarkwoodAdapterRuntime.IsHostStoryReady()) return;
        try
        {
            if (destTransform == null) return;                       // Keep unanchored messages local.
            if (destTransform.GetComponent<global::Player>() != null) return; // Player hints stay local.
            var t = destTransform.transform != null ? destTransform.transform : destTransform;
            DarkwoodAdapterRuntime.Instance?.BroadcastPresentation(PresentationKinds.CharacterMessage, $"{t.name}|{t.position.x}|{t.position.z}", message);
        }
        catch (Exception) { }
    }
}
