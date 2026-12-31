using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Prevent native inventory callbacks from duplicating effects during replay.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodReplayTriggerGuard
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(global::Core), nameof(global::Core.sendTriggerInfo), new[] { typeof(GameObject), typeof(EventTrigger.Type), typeof(string), typeof(bool) });
        yield return AccessTools.Method(typeof(global::Core), nameof(global::Core.sendTriggerInfo), new[] { typeof(GameObject), typeof(EventTrigger.Type), typeof(bool) });
    }

    // Cover all take and place overloads.
    private static bool Prefix(object[] __args)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.ReplayingAuthoritativeAction) return true;
        if (__args == null || __args.Length < 2) return true;
        if (__args[1] is EventTrigger.Type type &&
            (type == EventTrigger.Type.onTakeInvItem || type == EventTrigger.Type.onPlaceItem))
        {
            DarkwoodAdapterRuntime.LogMessage($"[REPLAY] Suppressed duplicate host trigger sendTriggerInfo({type}).");
            return false;
        }
        return true;
    }
}
