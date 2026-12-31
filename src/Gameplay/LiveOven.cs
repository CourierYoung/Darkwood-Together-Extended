// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether;

// Leave the stove, the player's own input lock, inventory, essence, skill
// selection and dream transitions to the game. Only the stove's clock writes
// are local. WorldFlow must still carry a real host pause or a joint dream.
internal static class LiveOven
{
    private static Player? owner;
    internal static bool Open => owner && owner == Player.Instance && owner.inLevelingMenu;

    private static void Begin(float scale)
    {
        // Decide before the first write, not on show(): the video can take
        // several frames to prepare, and a host pause may have arrived.
        bool local = CoopSaves.Active && CoopRooms.Active && DarkwoodAdapterRuntime.HostWorldLoaded;
        owner = local ? Player.Instance : null;
        if (!local) Time.timeScale = scale;
    }

    private static void SetPaused(bool paused)
    {
        if (!Open) Core.Paused = paused;
    }

    private static void Pause(bool keepMusic, float fade)
    {
        if (!Open) Core.pause(keepMusic, fade);
        else Fix.Log.LogInfo($"[Oven] local open, world paused={Core.Paused}");
    }

    private static void Resume(float fade, bool silent)
    {
        // hide() has already cleared inLevelingMenu. Match the original open
        // even when the connection changes or the host explicitly pauses.
        if (!owner || owner != Player.Instance) Core.unpause(fade, silent);
    }

    [HarmonyPatch]
    private static class Cooking
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            // show() just starts the coroutine. Its MoveNext performs both
            // the initial resume and the pause after the half-second fade.
            yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(LevelingMenu), "ShowCoroutine"));
            yield return AccessTools.Method(typeof(LevelingMenu), nameof(LevelingMenu.hide));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var scale = AccessTools.PropertySetter(typeof(Time), nameof(Time.timeScale));
            var paused = AccessTools.Field(typeof(Core), nameof(Core.Paused));
            var pause = AccessTools.Method(typeof(Core), nameof(Core.pause));
            var resume = AccessTools.Method(typeof(Core), nameof(Core.unpause));
            foreach (var op in instructions)
            {
                string? method = op.Calls(scale) ? nameof(Begin) :
                    op.StoresField(paused) ? nameof(SetPaused) :
                    op.Calls(pause) ? nameof(Pause) : op.Calls(resume) ? nameof(Resume) : null;
                if (method != null)
                {
                    op.opcode = OpCodes.Call;
                    op.operand = AccessTools.Method(typeof(LiveOven), method);
                }
                yield return op;
            }
        }
    }

    [HarmonyPatch(typeof(LevelingMenu), nameof(LevelingMenu.hide))]
    private static class Close
    {
        private static void Postfix()
        {
            if (Open || !owner) return;
            owner = null;
            Fix.Log.LogInfo($"[Oven] local close, world paused={Core.Paused}");
        }
    }
}
