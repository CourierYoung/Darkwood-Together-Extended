// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether;

// The original MainMenu owns all of Menu0, Options and the room pages.
// Only its in-world co-op lifetime gets local input capture. A true pause is
// still Core.pause, so WorldFlow delivers it to current peers and late joins.
internal static class LiveEscape
{
    private static MainMenu? owner;
    private static bool requested;
    private static int closedFrame = -1, toggledFrame = -1;
    internal static bool CapturesInput => owner || closedFrame == Time.frameCount;
    internal static bool GuestPaused => Core.Paused && CoopSaves.IsGuest &&
        DarkwoodAdapterRuntime.Instance?.HostPausePending == true;
    internal static bool PausedByHost => requested && Core.Paused;
    internal static bool CanPause(MainMenu menu) =>
        owner == menu && menu && Core.mainMenu && !Core.loadingGame && !Fix.InLobby &&
        CoopSaves.IsHost && CoopRooms.Active && DarkwoodAdapterRuntime.Instance!.IsHost &&
        menu.Menu0 && menu.Menu0.activeInHierarchy && (PausedByHost || !Core.Paused && Time.timeScale > 0);

    internal static void Toggle(MainMenu menu)
    {
        if (!CanPause(menu) || ControlGuide.InputBlocked || toggledFrame == Time.frameCount) return;
        toggledFrame = Time.frameCount;
        if (PausedByHost) Release();
        else
        {
            Core.pause(false, 0f);
            requested = Core.Paused;
        }
    }

    // Never resume a cinematic, a guest's copy of the host pause, or an
    // existing pause which this particular button did not start.
    internal static void Release()
    {
        if (!requested) return;
        requested = false;
        if (Core.Paused && !Core.loadingGame && Player.Instance)
            Core.unpause(0f, false);
    }

    private static void ClearClick()
    {
        var input = Singleton<InputScript>.Instance;
        if (!input) return;
        input.clicked = input.lmbDown = false;
        input.clickedTime = float.NegativeInfinity;
        input.didInstantAction = false;
    }

    [HarmonyPatch(typeof(MainMenu), "OnEnable")]
    private static class Enter
    {
        private static void Prefix(MainMenu __instance)
        {
            if (!Core.mainMenu || !CoopSaves.Active || Fix.InLobby ||
                !DarkwoodAdapterRuntime.HostWorldLoaded) return;
            owner = __instance;
            requested = false;
            ClearClick();
            var p = Player.Instance;
            if (p.alive && !p.dying && !DarkwoodDownedPatch.LocalDowned)
            {
                p.halt();
                if (p.aiming) p.onReleaseAim();
            }
        }
    }

    [HarmonyPatch(typeof(MainMenu), "OnDisable")]
    private static class Leave
    {
        private static void Postfix(MainMenu __instance)
        {
            if (!ReferenceEquals(owner, __instance)) return;
            owner = null;
            closedFrame = Time.frameCount;
            ClearClick();
            Release();
        }
    }

    private static void MenuPause(bool keepMusic, float fade)
    {
        if (!owner) Core.pause(keepMusic, fade);
    }
    private static void MenuResume(float fade, bool quiet)
    {
        if (!owner) Core.unpause(fade, quiet);
    }
    private static AudioObject? MenuTheme(string name, float gain, float delay, float start)
        => owner ? null : AudioController.Play(name, gain, delay, start);
    private static void MenuActive(GameObject obj, bool active)
    {
        // Invisible tk2d animators can skip hit frames. Keep the world camera
        // alive, including when a player enters the room page under Menu0.
        if (owner && Singleton<CamMain>.Instance && obj == Singleton<CamMain>.Instance.gameObject) return;
        obj.SetActive(active);
    }

    [HarmonyPatch]
    private static class MenuLifetime
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(MainMenu), "OnEnable");
            yield return AccessTools.Method(typeof(MainMenu), "OnDisable");
        }
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var pause = AccessTools.Method(typeof(Core), nameof(Core.pause));
            var resume = AccessTools.Method(typeof(Core), nameof(Core.unpause));
            var active = AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive));
            var theme = AccessTools.Method(typeof(AudioController), nameof(AudioController.Play),
                new[]{typeof(string), typeof(float), typeof(float), typeof(float)});
            foreach (var op in instructions)
            {
                string? replacement = op.Calls(pause) ? nameof(MenuPause) : op.Calls(resume) ? nameof(MenuResume) :
                    op.Calls(active) ? nameof(MenuActive) : op.Calls(theme) ? nameof(MenuTheme) : null;
                if (replacement != null)
                {
                    op.opcode = OpCodes.Call;
                    op.operand = AccessTools.Method(typeof(LiveEscape), replacement);
                }
                yield return op;
            }
        }
    }

    // Player.inMenu() is also consulted by Core.unpause. Only add the
    // movement guard here so a guest can stay in Options when play resumes.
    private static bool MovementLocked(Player player) => CapturesInput || player.inMenu();
    [HarmonyPatch(typeof(Player), "ProcessMovement")]
    private static class Movement
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var test = AccessTools.Method(typeof(Player), nameof(Player.inMenu));
            foreach (var op in instructions)
            {
                if (op.Calls(test))
                {
                    op.opcode = OpCodes.Call;
                    op.operand = AccessTools.Method(typeof(LiveEscape), nameof(MovementLocked));
                }
                yield return op;
            }
        }
    }

    // This check comes after Esc and native menu navigation but before
    // gameplay clicks/hotbar. Setting Core.forbidInputs would also block hits.
    private static bool IgnoreActions()
    {
        if (CapturesInput || Core.forbidInputs) return true;
        if (!GuestPaused) return false;
        ClearClick();
        return true;
    }
    [HarmonyPatch(typeof(InputScript), "LateUpdate")]
    private static class Actions
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var test = AccessTools.PropertyGetter(typeof(Core), nameof(Core.forbidInputs));
            foreach (var op in instructions)
            {
                if (op.Calls(test)) op.operand = AccessTools.Method(typeof(LiveEscape), nameof(IgnoreActions));
                yield return op;
            }
        }
    }

    // A guest may have been reading a normally non-pausing map or journal
    // when the host stopped time. Vanilla unpause waits for those screens to
    // close. Release only a pause owned by WorldFlow, without closing the page.
    [HarmonyPatch(typeof(DarkwoodAdapterRuntime), "ReleaseFlowPause")]
    private static class ResumeReading
    {
        private static void Prefix(DarkwoodAdapterRuntime __instance, bool ___ownsPause)
        {
            if (!___ownsPause || !Core.Paused || __instance.HostPausePending ||
                !__instance.IsPartyLocation || !CoopSaves.IsGuest || Core.EnteringDream ||
                Core.loadingGame || !Player.Instance || !Player.Instance.inMenu() ||
                !(DarkwoodMapPatch.LocalMapOpen || DarkwoodLocalMenuPatch.LocalMenuOpen || LiveOven.Open)) return;
            // Same state changes as Core.unpause. The original flow handler
            // completes the ownership hand-off after this prefix.
            Time.timeScale = 1f;
            Core.Paused = false;
            AudioController.UnpauseAll(1f);
        }
    }

    // Newly synchronized items keep their save ID while a menu is up.
    private static bool AtTitle() => Core.mainMenu && !owner;
    [HarmonyPatch(typeof(DarkwoodEntityScanner), nameof(DarkwoodEntityScanner.ToPersistentId))]
    private static class WorldIdentity
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var flag = AccessTools.Field(typeof(Core), nameof(Core.mainMenu));
            foreach (var op in instructions)
            {
                if (op.LoadsField(flag))
                {
                    op.opcode = OpCodes.Call;
                    op.operand = AccessTools.Method(typeof(LiveEscape), nameof(AtTitle));
                }
                yield return op;
            }
        }
    }
}
