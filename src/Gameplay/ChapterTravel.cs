#nullable disable
using System.Collections;
using System.Linq;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static void InstallChapters()
        {
            Hook(typeof(GameEvent),"fire",nameof(GuardChapterExit));
            Hook(RT,"get_CoopChangingChapter",after:nameof(KeepChapterConnection));
            Hook(typeof(GameEvents),"fire",nameof(WaitAtRoad));
            Hook(typeof(Dreams),"prepareDream",after:nameof(ResumeAtRoad));
            Hook(typeof(OutsideLocations),"leaveAllLocations",after:nameof(RestoreMissingDream));
        }

        // A host accepting a guest mid-dream saves the temporary map. The game stores
        // the map name and grid without a dream root, so direct entry stalls at 85%.
        // Recreate a missing root at the original position via the pre-entry state.
        static void RestoreMissingDream(OutsideLocations __instance,bool __0)
        {
            // Some saves call prepareDream without setting playerInOutsideLocation.
            if(!__0 || !Core.loadingGame ||
               !CoopSaves.Active)return;
            string name=__instance.currentLocationName;
            if(string.IsNullOrEmpty(name) || !__instance.spawnedLocations.TryGetValue(name,out var loc) || loc)return;
            var dreams=Singleton<Dreams>.Instance;
            var grid=Singleton<WorldGrid>.Instance;
            if(!dreams || dreams.dreaming || !grid || dreams.allPresets==null)return;
            var preset=dreams.allPresets.FirstOrDefault(x=>x && x.name==name);
            if(!preset)return;
            var orphan=grid.getGrid(name);
            int index=__instance.actualSpawnedLocationsCount-1;
            var positions=(System.Collections.Generic.List<Vector3>)Read(__instance,"locationPositions");
            if(orphan!=null)
            {
                int same=positions.FindIndex(pos=>(pos-orphan.position).sqrMagnitude<1f);
                if(same>=0)index=same;
            }
            if(index<0 || index>=positions.Count || !grid.grids.Any(g=>g.name=="World"))return;
            grid.setGrid("World");
            if(orphan!=null)grid.grids.Remove(orphan);
            __instance.spawnedLocations.Remove(name);
            __instance.actualSpawnedLocationsCount=index;
            __instance.playerInOutsideLocation=false;
            __instance.currentLocationName=string.Empty;
            revisitingStreet=name==Town?__instance:null;
            dreams.preset=preset;
            dreams.wantToDream=true;
            Log.LogInfo($"[Together] Restored temporary scene {name} at index {index}");
        }

        const string Town="epilog_part1a_dream", Road="outside_roadToHome_01";
        static OutsideLocations revisitingStreet;
        static GameEvents roadGate;
        static float roadRetry;
        static bool enteringTown;

        // Wait for everyone to confirm before removing the road or fading out the first arrival.
        static bool WaitAtRoad(GameEvents __instance)
        {
            if(!IsBed(__instance) && !SceneAllowed(__instance))return false;
            if(enteringTown || !__instance || __instance.fired || __instance.name!="transportToNextPartOfEpilogue_roadToHome" ||
               !Playing || !Property<bool>(Game,"PartyActive") || !Singleton<OutsideLocations>.Instance ||
               Singleton<OutsideLocations>.Instance.currentLocationName!=Road ||
               !__instance.events.Any(e=>e.type==GameEvent.Type.startDream && e.Value==Town))return true;
            if(roadGate!=__instance || Now>=roadRetry)
            {
                roadGate=__instance;
                RequestRoad();
            }
            return false;
        }
        static void RequestRoad()
        {
            roadRetry=Now+3;
            Invoke(Game,"VoteEntry","dream:"+Town,Town);
        }
        static void RoadFrame()
        {
            if(!roadGate || enteringTown || Now<roadRetry || !Playing || Core.forbidInputs || Core.Paused)return;
            var loc=Singleton<OutsideLocations>.Instance;
            if(roadGate.fired || !loc || loc.currentLocationName!=Road){roadGate=null;return;}
            roadRetry=Now+3;
            var col=roadGate.GetComponent<Collider>();
            if(!col || !col.enabled || !col.bounds.Contains(Player.Instance.transform.position))return;
            if(!Property<bool>(Game,"PartyActive"))
            {
                if(Hosting && Connected.Count==0){var door=roadGate;roadGate=null;door.fire();}
                return;
            }
            var status=(InstanceMessage)Read(Game,"entryStatus");
            if(status.Op!=InstanceOp.Waiting)RequestRoad();
        }
        static void ResumeAtRoad(string __0,ref IEnumerator __result)
        {
            if(__0!=Town || !Playing || !(bool)Read(Game,"replayEntry"))return;
            if(!roadGate)roadGate=Object.FindObjectsOfType<GameEvents>().FirstOrDefault(g=>g && !g.fired &&
                g.name=="transportToNextPartOfEpilogue_roadToHome" && g.events.Any(e=>e.type==GameEvent.Type.startDream && e.Value==Town));
            if(!roadGate)return;
            var door=roadGate;
            roadGate=null;
            __result=RunRoadEvent(door,__result);
        }
        static IEnumerator RunRoadEvent(GameEvents door,IEnumerator vanilla)
        {
            if(!door || door.fired){yield return vanilla;yield break;}
            // The synchronized entry already set startingDream. Let vanilla fade out, remove the road,
            // save, and prepare the dream. The next prepareDream call bypasses this hook.
            enteringTown=true;
            try{door.fire();}
            finally{enteringTown=false;}
            yield break;
        }

        // The exit locks input and fades out before calling the host-only generateChapter.
        // Hold guests before the fade while allowing local teleports and solo travel.
        static bool GuardChapterExit(GameEvent __instance,GameObject __0,ref IEnumerator __result)
        {
            // Rebuilding the city retriggers its entry event. Suppress the duplicate count
            // while preserving first entry, other clues, and the solo story.
            if(revisitingStreet && revisitingStreet==Singleton<OutsideLocations>.Instance &&
                __instance.type==GameEvent.Type.worldFlag && __instance.Value=="epilogue_numberOfWeirdEventsSeen" &&
                __instance.relentlessPursuit && __instance.intValue==1 && __0 &&
                __0.name=="epilogue_onDiscoverWeirdEvent_buildingsLoop")
            {
                revisitingStreet=null;
                if(Singleton<Flags>.Instance && Singleton<Flags>.Instance.getFlagInt(__instance.Value)>0)
                {
                    __result=WaitForHostExit();
                    Log.LogInfo("[Together] Preserved clue count on city re-entry");
                    return false;
                }
            }
            if(__instance.type!=GameEvent.Type.transportPlayerToObject || !__instance.activeModifier ||
                __instance.intValue!=2 || !Visiting || Game.CurrentScene!="chapter1")return true;
            __result=WaitForHostExit();
            Tip("Gather at the exit to start Chapter 2.",5);
            return false;
        }
        static IEnumerator WaitForHostExit(){yield break;}

        // The framework clears waitingChapter when a guest requests a connection.
        // Keep the menu waiting until the save and scene have finished loading.
        static void KeepChapterConnection(DarkwoodAdapterRuntime __instance,ref string ___expectedChapter,ref bool __result)
        {
            if(__result || string.IsNullOrEmpty(___expectedChapter))return;
            if(__instance.IsQuitting || Client(__instance)==null ||
                __instance.State==ConnectionState.Failed || __instance.State==ConnectionState.Disconnected ||
                (__instance.State==ConnectionState.Ready && !Core.loadingGame && Player.Instance))
            {
                ___expectedChapter=string.Empty;
                return;
            }
            __result=true;
        }
    }
}
