using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Make the guest load the downloaded save during WorldGenerator.Start.
/// </summary>
[HarmonyPatch(typeof(WorldGenerator), "Start")]
public static class DarkwoodLoadPatch
{
    public static void Prefix()
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.ClientSaveLoadPending) return;
        var before = global::Core.loadingGame;
        global::Core.loadingGame = true;
        global::Core.loadedGame = true;
        DarkwoodAdapterRuntime.LogMessage($"Guest load in progress. Setting loadingGame from {before} to true during WorldGenerator.Start.");
    }
}

/// <summary>
/// Skip path graph linking on guests.
/// </summary>
[HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.joinPaths))]
public static class DarkwoodJoinPathsPatch
{
    public static bool Prefix()
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || !runtime.ClientSaveLoadPending) return true;
        DarkwoodAdapterRuntime.LogMessage("Guest skipped joinPaths. Client proxies do not require a navigation graph.");
        return false;
    }
}

/// <summary>Skip path graph deserialization on guest loads.
/// The guest save may contain no navigation graph.
/// Deserializing an empty graph can block loading.</summary>
[HarmonyPatch(typeof(Pathfinding.AstarData), "DeserializeGraphs", new[]{ typeof(byte[]) })]
public static class DarkwoodGraphDeserializePatch
{
    public static bool Prefix()
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || !runtime.ClientSaveLoadPending) return true;
        // Separate time spent in scene initialization from save parsing and compatibility checks.
        var phase = DarkwoodLoadFinishedPatch.EntryRealtime > 0f
            ? $" , {Time.realtimeSinceStartup - DarkwoodLoadFinishedPatch.EntryRealtime:F1} s after loading started"
            : " (scene initialization)";
        DarkwoodAdapterRuntime.LogMessage($"Guest skipped AstarData.DeserializeGraphs because the host omitted the graph{phase}.");
        return false;
    }
}

/// <summary>
/// Attach the completion callback to the SaveManager instance performing the load.
/// Register it at load entry because scaled timers can stall.
/// </summary>
[HarmonyPatch(typeof(SaveManager), "Load", new[]{ typeof(bool), typeof(bool) })]
public static class DarkwoodLoadFinishedPatch
{
    /// <summary>Unscaled start time of loading, or zero before the first attempt.</summary>
    internal static float EntryRealtime;

    /// <summary>Count load attempts for this guest session.
    /// A second load duplicates objects and makes bindings ambiguous.</summary>
    internal static int LoadAttempts;

    /// <summary>Reset counters when loading a new guest session.</summary>
    internal static void ResetAttempts() { LoadAttempts = 0; EntryRealtime = 0f; }

    // WorldGenerator always passes Load() to StartCoroutine, including a rejected duplicate.
    private static System.Collections.IEnumerator CompletedLoad() { yield break; }

    public static bool Prefix(SaveManager __instance, ref System.Collections.IEnumerator __result)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || !runtime.ClientSaveLoadPending) return true;
        if (LoadAttempts >= 1)
        {
            __result = CompletedLoad();
            DarkwoodAdapterRuntime.LogMessage($"[LOAD-FIX] Ignoring duplicate SaveManager.Load attempt {LoadAttempts + 1} to prevent duplicate objects.");
            return false;
        }
        LoadAttempts++;
        EntryRealtime = Time.realtimeSinceStartup;
        DarkwoodAdapterRuntime.LogMessage($"Attached the client completion callback on SaveManager.Load attempt {LoadAttempts}.");
        DarkwoodAdapterRuntime.AttachLoadFinishedCallback(__instance);
        return true;
    }
}
