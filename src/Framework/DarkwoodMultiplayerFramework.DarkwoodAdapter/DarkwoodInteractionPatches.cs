using System;
using System.Collections.Generic;
using System.Reflection;
using DarkwoodMultiplayerFramework.Core;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Client-side interceptors that convert melee attacks and world interactions into
/// host-authoritative ActionRequests. The original game mutation is skipped locally:
/// the authoritative result is applied when the host confirms.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodMeleeAttackPatch
{
    // Verified signature (Assembly-CSharp): private void Player.attack(float staminaStrengthModifier = 1f).
    // This is where the game spawns the MeleeSensor that applies local damage.
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Player), "attack", new[] { typeof(float) });

    private static bool Prefix(Player __instance)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || runtime.State != ConnectionState.Ready)
            return true;
        if (__instance != Player.Instance)
            return true;
        // Melee only: firearms and throwables stay on the vanilla local path for now
        // (documented limitation: unsynchronized ranged combat).
        if (InvItemClass.isNull(__instance.currentItem) || __instance.currentItem.baseClass == null || !__instance.currentItem.baseClass.isMelee)
            return true;

        // When the request is sent, suppress the local MeleeSensor; otherwise fall back
        // to the vanilla local attack so the input is not silently swallowed.
        return !runtime.TryRequestMeleeAttack(__instance, __instance.specialAttacking);
    }
}

/// <summary>
/// The host decides door interactions so both sides use the same door state.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodDoorTogglePatch
{
    // Verified signature: public void Door.openClose(Transform openerTransform).
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Door), "openClose", new[] { typeof(Transform) });

    private static bool Prefix(Door __instance, Transform openerTransform)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || runtime.State != ConnectionState.Ready)
            return true;
        if (runtime.replication.ApplyingRemote) return true; // Allow replay without echoing the request.
        if (openerTransform == null || openerTransform.GetComponent<Player>() != Player.Instance)
            return true; // Keep native behaviour for AI and animation triggers.
        // Wait for the host to resolve the request.
        if (runtime.TryRequestDoorToggle(__instance))
            return false;
        // Allow local interaction when the door has no network binding.
        DarkwoodAdapterRuntime.LogMessage("[DOOR] Door has no entity ID. Handling locally.");
        return true;
    }
}

#if !TOGETHER
/// <summary>Player-initiated window barricades run locally (trust model) and notify the host.</summary>
[HarmonyPatch]
internal static class DarkwoodWindowBarricadePatch
{
    // Verified signature: public void Window.barricade(int destHealth = 0, bool byPlayer = false).
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Window), "barricade", new[] { typeof(int), typeof(bool) });

    private static void Postfix(Window __instance, int destHealth, bool byPlayer)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || runtime.State != ConnectionState.Ready)
            return;
        // The vanilla flow calls barricade with byPlayer=false from ConstructionMenu;
        // the selectedObject check isolates the player-initiated call.
        if (!byPlayer && (Player.Instance == null || Player.Instance.selectedObject != __instance.transform))
            return;
        runtime.TryRequestWindowBarricade(__instance, destHealth);
    }
}

#endif

/// <summary>Player-initiated item toggles (lamps, machines, containers) run locally and notify the host.</summary>
[HarmonyPatch]
internal static class DarkwoodItemActivatePatch
{
    // Verified signature: public bool Item.activate().
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(Item), "activate", Type.EmptyTypes);

    // Record who initiated the native activation and report the resulting state.
    private static bool Prefix(Item __instance, ref bool __state)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        __state = runtime != null && runtime.IsClient && runtime.State == ConnectionState.Ready
                  && Player.Instance != null && Player.Instance.selectedObject == __instance.transform;
        if (!__state) return true;
        // Wait for host confirmation before changing a generator or its power network.
        var generator = __instance != null ? (__instance.GetComponent<Generator>() ?? __instance.GetComponentInChildren<Generator>(true)) : null;
        if (generator != null)
        {
            var hasId = runtime.replication.TryGetId(__instance, out var genId);
            DarkwoodAdapterRuntime.LogMessage($"[GEN-INTERCEPT] item={__instance.name} generator={generator.name} hasEntityId={hasId}{(hasId ? $" id={genId}" : "")}");
            if (hasId) runtime.TryRequestStateObjectInteract(genId, "toggle");
            else DarkwoodAdapterRuntime.LogMessage("[GEN-INTERCEPT] Generator has no entity ID. Skipping activation to avoid duplicate changes.");
            __state = false; // Suppress both the native call and the report.
            return false;
        }
        return true;
    }

    private static void Postfix(Item __instance, bool __state)
    {
        if (__state) return;
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null) return;
        // Broadcast host changes immediately after native activation.
        if (runtime.IsHost && runtime.State == ConnectionState.Ready && __instance != null)
        {
            var gen = __instance.GetComponent<Generator>() ?? __instance.GetComponentInChildren<Generator>(true);
            if (gen != null)
            {
                runtime.BroadcastHostGeneratorToggle(__instance, gen);
                return;
            }
            if (__instance.isLight)
            {
                try
                {
                    if (runtime.replication.TryGetId(__instance, out var lid))
                    {
                        DarkwoodAdapterRuntime.LogMessage($"[LAMP-LOCAL] Host switched light id={lid.Value:X8} name={__instance.name} isOn={__instance.isOn}. Broadcasting state.");
                        runtime.Actions?.BroadcastExecuted(runtime, lid, DarkwoodMultiplayerFramework.DarkwoodAdapter.Actions.ActionSyncManager.Keys.LampToggle, new byte[] { (byte)(__instance.isOn ? 1 : 0) });
                    }
                }
                catch (Exception) { }
                return;
            }
            return; // Periodic state covers other host items.
        }
        // A ground item click sends only a pickup request.
        if (__instance != null && __instance.isDroppedItem) return;
        runtime.TryRequestItemActivate(__instance);
    }
}
