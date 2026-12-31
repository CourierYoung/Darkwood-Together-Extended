using HarmonyLib;
using Pathfinding;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Guard location checks when a guest has no navigation graph.
/// </summary>
[HarmonyPatch]
internal static class DarkwoodWhereAmIDefensePatch
{
    // Skip native location checks until the required state exists.
    [HarmonyPatch(typeof(WhereAmI), "checkWhereAmI")]
    private static class WhereAmIPrefixPatch
    {
        private static bool Prefix(WhereAmI __instance, UnityEngine.Transform ____transform,
            UnityEngine.Collider[] ___objectsAroundPlayer)
        {
            var runtime = DarkwoodAdapterRuntime.Instance;
            if (runtime == null || (!runtime.IsHost && !runtime.IsClient)) return true;
            var player = Player.Instance;
            // OnEnable can start the interval coroutine before Start. Disabling a script
            // alone does not cancel a coroutine already running on an active object.
            return __instance != null && __instance.isActiveAndEnabled && ____transform != null
                && ___objectsAroundPlayer != null && player != null && player._transform != null;
        }
    }

    // Avoid repeated path requests while no graph is available.
    [HarmonyPatch(typeof(AstarPath), "StartPath", new[] { typeof(Path), typeof(bool) })]
    private static class StartPathPrefixPatch
    {
        private static bool Prefix(Path p)
        {
            var runtime = DarkwoodAdapterRuntime.Instance;
            if (runtime == null || !runtime.IsClient) return true;
            var active = AstarPath.active;
            if (active == null || active.graphs == null || active.graphs.Length == 0)
            {
                p?.Error();
                return false;
            }
            return true;
        }
    }
}
