#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;
using PathologicalGames;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static bool outcomePlaying,creditsLoading,applicationClosing;
        internal static void BeginShutdown() => applicationClosing=true;
        static void InstallEnding()
        {
            Hook(typeof(EpilogueOutcomes),"Start",nameof(WatchOutcome));
            Hook(typeof(EpilogueOutcomes),"goToCredits",nameof(FinishAdventure));
            Hook(typeof(Character),"onBansheeOutOfSightOfPlayer",nameof(CanShowBansheeOverlay));
            Hook(RT,"MarkSceneChanged",after:nameof(EndSceneChanged));
            Hook(typeof(Core),"RemovePooledPrefab",nameof(PoolStillAlive),args:new[]{typeof(Transform)});
            Hook(RT,"TickRemovalReporter",nameof(InWorld),rewrite:nameof(KeepRemovalHistory));
            Hook(typeof(OutsideLocations),"destroyLocation",nameof(LeaveOutside));
            Hook(typeof(Dreams),"destroyDream",nameof(LeaveDream));
        }

        // Each player reads the ending at their own pace. One player reaching the
        // credits must let the other finish reading before leaving the game.
        static void WatchOutcome()
        {
            if(Game && Game.CurrentScene=="chapter2" && DarkwoodMultiplayerFramework.DarkwoodAdapter.CoopSaves.Active)outcomePlaying=true;
        }
        static void FinishAdventure()
        {
            if(!outcomePlaying || creditsLoading)return;
            creditsLoading=true;
            Log.LogInfo("[Together] Credits reached. Stopping world synchronization.");
            CoopRooms.Close();
        }
        static void EndSceneChanged(string __0)
        {
            if(__0=="credits")return;
            outcomePlaying=creditsLoading=false;
        }
        internal static bool EndingActive => outcomePlaying;
        // Character.OnDestroy can run after the world UI has already gone.
        // During gameplay the original visual and sound effects are unchanged.
        static bool CanShowBansheeOverlay() => !applicationClosing && !creditsLoading &&
            (!CoopSaves.Active || (Player.Instance && Singleton<UI>.Instance));

        static bool PoolStillAlive(Transform __0)
        {
            // Unity may already have destroyed both pools and the session on application exit.
            if(applicationClosing)return false;
            // A disconnected guest can return to the menu while the application keeps running.
            if(!creditsLoading && !Core.mainMenu && !Core.loadingGame && Core.coreStarted)return true;
            // OnDestroy can run after the effect and UI pools are gone during a scene unload.
            var pools=PoolManager.Pools;
            return __0 && pools!=null && pools.ContainsKey("FX") && pools["FX"] && pools.ContainsKey("UI") && pools["UI"];
        }
        static bool InWorld()
        {
            if(!Game || !Game.IsClient)return false;
            return !outcomePlaying && !Core.loadingGame && Core.coreStarted && Player.Instance &&
                !Player.Instance.inEpilogue && (Game.CurrentScene=="chapter1" || Game.CurrentScene=="chapter2");
        }
        static void LeaveOutside(OutsideLocations __instance,string __0)
        {
            if(Visiting && !string.IsNullOrEmpty(__0))RetireLocation(__instance.getLocation(__0));
        }
        static void LeaveDream(Dreams __instance)
        {
            if(Visiting)RetireLocation(__instance.dreamLocation);
        }
        static void RetireLocation(Location location)
        {
            if(!location || World(Game)==null)return;
            // Skip the outgoing scene so its teardown cannot look like mass item removal.
            var known=(HashSet<long>)Read(Game,"reportedRemoval");
            foreach(var pair in World(Game).Entities())
                if(pair.Key.IsPersistent && pair.Value && pair.Value.transform.IsChildOf(location.transform))
                    known.Add(unchecked((long)pair.Key.Value));
        }
        static IEnumerable<CodeInstruction> KeepRemovalHistory(IEnumerable<CodeInstruction> source)
        {
            // Clearing the previous 512-entry cache replayed recently reported entities.
            // Limit entries to the current world and release them in StopNetwork.
            int edits=0;
            foreach(var op in source)
            {
                if(op.opcode==OpCodes.Ldc_I4 && (int)op.operand==512){op.operand=int.MaxValue;edits++;}
                yield return op;
            }
            if(edits!=1)throw new InvalidProgramException("Missing removal cache bound");
        }
    }
}
