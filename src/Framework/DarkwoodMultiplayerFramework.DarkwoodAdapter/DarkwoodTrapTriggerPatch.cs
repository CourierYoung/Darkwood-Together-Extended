using System;
using System.Reflection;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter.World;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Propagate the native trap activation immediately in both directions.
/// Suppress reports triggered by remote replay.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodTrapTriggerPatch
{
    // Native hook for Trigger.switchToTriggered().
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Trigger), "switchToTriggered", Type.EmptyTypes);

    private static void Postfix(Trigger __instance)
    {
        DarkwoodAdapterRuntime runtime;
        try { runtime = DarkwoodAdapterRuntime.Instance; }
        catch (Exception) { return; }
        if (runtime == null || runtime.IsQuitting || runtime.State != ConnectionState.Ready) return;
        if (runtime.replication.ApplyingRemote) return; // The host already broadcast this activation.
        if (__instance == null || __instance.gameObject == null) return;
        // Look for the trap item on this object or a parent.
        var item = __instance.GetComponent<Item>() ?? __instance.GetComponentInParent<Item>(true);
        if (item == null || !BearTrapStateAdapter.IsBearTrap(item)) return;
        if (!runtime.replication.TryGetId(item, out var id)) return;
        try
        {
            if (runtime.IsHost)
            {
                DarkwoodAdapterRuntime.LogMessage($"[TRAP-TRIGGER] Host broadcast trap activation item={item.name} id={id.Value:X8} persistent={id.IsPersistent}");
                runtime.BroadcastStateNow(id);
            }
            else if (runtime.IsClient)
            {
                runtime.ReportTrapTriggeredLocally(item, id);
            }
        }
        catch (Exception error)
        {
            DarkwoodAdapterRuntime.LogMessage($"[TRAP-TRIGGER] Failed to relay trap activation: {error.Message}");
        }
    }
}

/// <summary>
/// Capture the point where stepping on a trap actually sets its triggered flag.
/// Broadcast from the host or report from the guest after the state changes.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodTrapAfterTriggerPatch
{
    private static readonly System.Collections.Generic.Dictionary<Trigger, Core.EntityId> pendingIds = new System.Collections.Generic.Dictionary<Trigger, Core.EntityId>();

    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Trigger), "OnAfterTrigger", new[] { typeof(Collider), typeof(bool) });

    private static void Prefix(Trigger __instance)
    {
        DarkwoodAdapterRuntime runtime;
        try { runtime = DarkwoodAdapterRuntime.Instance; }
        catch (Exception) { return; }
        if (runtime == null || runtime.IsQuitting || runtime.State != ConnectionState.Ready) return;
        if (runtime.replication.ApplyingRemote) return;
        if (__instance == null || __instance.gameObject == null) return;
        var item = __instance.GetComponent<Item>() ?? __instance.GetComponentInParent<Item>(true);
        if (item == null || !BearTrapStateAdapter.IsBearTrap(item)) return;
        if (!runtime.replication.TryGetId(item, out var id)) return;
        try { lock (pendingIds) pendingIds[__instance] = id; }
        catch (Exception) { }
    }

    private static void Postfix(Trigger __instance)
    {
        DarkwoodAdapterRuntime runtime;
        try { runtime = DarkwoodAdapterRuntime.Instance; }
        catch (Exception) { return; }
        if (runtime == null || runtime.IsQuitting || runtime.State != ConnectionState.Ready) return;
        Core.EntityId id;
        lock (pendingIds)
        {
            if (!pendingIds.TryGetValue(__instance, out id)) return;
            pendingIds.Remove(__instance);
        }
        try
        {
            if (runtime.IsHost)
            {
                DarkwoodAdapterRuntime.LogMessage($"[TRAP-TRIGGER] Host broadcast OnAfterTrigger id={id.Value:X8} persistent={id.IsPersistent}");
                runtime.BroadcastStateNow(id);
            }
            else if (runtime.IsClient)
            {
                DarkwoodAdapterRuntime.LogMessage($"[TRAP-REPORT] Guest reported OnAfterTrigger id={id.Value:X8} persistent={id.IsPersistent}");
                var item = __instance != null ? (__instance.GetComponent<Item>() ?? __instance.GetComponentInParent<Item>(true)) : null;
                runtime.ReportTrapTriggeredLocally(item, id);
            }
        }
        catch (Exception error)
        {
            DarkwoodAdapterRuntime.LogMessage($"[TRAP-TRIGGER] Failed to relay OnAfterTrigger: {error.Message}");
        }
    }
}
