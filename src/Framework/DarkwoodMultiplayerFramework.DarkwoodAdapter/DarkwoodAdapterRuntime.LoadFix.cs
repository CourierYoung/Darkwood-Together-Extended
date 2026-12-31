using System;
using DarkwoodMultiplayerFramework.Core;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    private bool clientSaveLoadKicked;
    private float nextWorldGenProbeAt;

    /// <summary>
    /// Recover when WorldGenerator.Start misses the host save.
    /// Without a registered generator the guest can wait forever for SaveManager.Load.
    /// The loading screen also needs a valid generator when the load finishes.
    /// Start the fallback load at most once.
    /// </summary>
    internal void TickClientSaveLoadAssist()
    {
        if (!IsClient || !SaveState.ClientSaveLoadPending) return;
        if (clientSession == null || clientSession.Session.Lifecycle.State != ConnectionState.LoadingSave) return;
        var elapsed = SaveState.LoadStartedAt > 0f ? Time.unscaledTime - SaveState.LoadStartedAt : 0f;

        // Register the generator before the loading screen needs it.
        try
        {
            if (Singleton<WorldGenerator>.Instance == null)
            {
                var wg = UnityEngine.Object.FindObjectOfType<WorldGenerator>(true);
                if (wg != null)
                {
                    if (!wg.gameObject.activeSelf) wg.gameObject.SetActive(true);
                    wg.registerMe();
                    LogMessage($"[LOAD-FIX] Registered missing WorldGenerator name={wg.name} active={wg.gameObject.activeSelf}.");
                }
                else if (Time.unscaledTime >= nextWorldGenProbeAt)
                {
                    nextWorldGenProbeAt = Time.unscaledTime + 5f;
                    LogMessage($"[LOAD-FIX] No WorldGenerator found, including inactive objects. Waited {elapsed:F0} s.");
                }
            }
        }
        catch (Exception error) { log?.LogWarning($"[LOAD-FIX] Failed to register WorldGenerator: {error.Message}"); }

        // Start the fallback only after registration and only if the native load has not begun.
        if (clientSaveLoadKicked) return;
        if (DarkwoodLoadFinishedPatch.EntryRealtime > 0f) return; // Already loading.
        if (elapsed < 3f) return;                                  // Allow time for the delayed native call.
        try
        {
            var sm = Singleton<SaveManager>.Instance;
            if (sm == null) return;
            if (Singleton<WorldGenerator>.Instance == null) return;
            clientSaveLoadKicked = true;
            LogMessage($"[LOAD-FIX] No native save load after {elapsed:F0} s. Starting SaveManager.Load.");
            sm.StartCoroutine(sm.Load());
        }
        catch (Exception error) { log?.LogWarning($"[LOAD-FIX] Failed to start fallback save load: {error.Message}"); }
    }
}
