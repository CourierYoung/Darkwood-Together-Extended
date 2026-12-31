using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Spread guest save loading over multiple frames.
///
/// The native batch of 500 objects can stall a frame.
///
/// Use smaller batches only while loading a downloaded save.
/// </summary>
[HarmonyPatch(typeof(SaveManager), "loadObjs")]
internal static class DarkwoodLoadSlicePatch
{
    private const int SliceSize = 25;
    private const int UnloadInterval = 500;

    private static bool Prefix(SaveManager __instance, List<SaveManager.SavedObj> savedObjs, bool Dynamic, ref IEnumerator __result)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null || !runtime.IsClient || !runtime.ClientSaveLoadPending) return true;
        if (savedObjs == null || savedObjs.Count == 0) return true;
        DarkwoodAdapterRuntime.LogMessage($"Loading {savedObjs.Count} objects in batches of {SliceSize} per frame.");
        __result = new SlicedLoadEnumerator(__instance, savedObjs, Dynamic);
        return false;
    }

    private sealed class SlicedLoadEnumerator : IEnumerator
    {
        private static readonly MethodInfo LoadObjMethod =
            AccessTools.Method(typeof(SaveManager), "loadObj", new[] { typeof(SaveManager.SavedObj), typeof(bool) })
            ?? throw new MissingMethodException(typeof(SaveManager).FullName, "loadObj");
        private static readonly FieldInfo ObjectsLeftField =
            AccessTools.Field(typeof(SaveManager), "objsLeftToLoad")
            ?? throw new MissingFieldException(typeof(SaveManager).FullName, "objsLeftToLoad");
        private static readonly FieldInfo TotalObjectsField =
            AccessTools.Field(typeof(SaveManager), "totalObjsToLoad")
            ?? throw new MissingFieldException(typeof(SaveManager).FullName, "totalObjsToLoad");
        private static readonly MethodInfo UnloadTexturesMethod =
            AccessTools.Method(typeof(Controller), "unloadTextures");

        private readonly SaveManager manager;
        private readonly List<SaveManager.SavedObj> list;
        private readonly bool isDynamic;
        private int index;
        private int processedSinceUnload;
        private bool finished;

        public SlicedLoadEnumerator(SaveManager manager, List<SaveManager.SavedObj> list, bool isDynamic)
        {
            this.manager = manager;
            this.list = list;
            this.isDynamic = isDynamic;
            index = list.Count - 1;
        }

        public object Current => null!;
        public void Reset() { }

        public bool MoveNext()
        {
            if (finished) return false;
            try
            {
                var slice = 0;
                while (index >= 0 && slice < SliceSize)
                {
                    var saved = list[index];
                    index--;
                    slice++;
                    processedSinceUnload++;
                    if (saved == null) continue;
                    try
                    {
                        LoadObjMethod.Invoke(manager, new object[] { saved, isDynamic });
                    }
                    catch (Exception error)
                    {
                        DarkwoodAdapterRuntime.LogMessage($"Skipping damaged save object {saved.Name} ({error.Message}).");
                    }
                    if (processedSinceUnload >= UnloadInterval)
                    {
                        processedSinceUnload = 0;
                        InvokeUnloadTextures();
                    }
                }
                if (index < 0)
                {
                    InvokeUnloadTextures();
                    finished = true;
                }
                UpdateProgress(slice);
                return !finished;
            }
            catch (Exception error)
            {
                DarkwoodAdapterRuntime.LogMessage($"Guest load interrupted: {error.Message}.");
                finished = true;
                return false;
            }
        }

        private void UpdateProgress(int slice)
        {
            try
            {
                var objsLeft = (int)(ObjectsLeftField.GetValue(manager) ?? 0);
                var total = (int)(TotalObjectsField.GetValue(manager) ?? 0);
                ObjectsLeftField.SetValue(manager, objsLeft - slice);
                var worldGen = Singleton<WorldGenerator>.Instance;
                if (worldGen != null && total > 0)
                {
                    var loaded = total - Math.Max(0, objsLeft - slice);
                    worldGen.percentLoaded = loaded / (total * 2f) * 100f;
                }
            }
            catch
            {
                // Progress reporting is optional.
            }
        }

        private void InvokeUnloadTextures()
        {
            if (UnloadTexturesMethod == null) return;
            try
            {
                var controller = Singleton<Controller>.Instance;
                if (controller != null) UnloadTexturesMethod.Invoke(controller, null);
            }
            catch
            {
                // Continue loading if memory cleanup fails.
            }
        }
    }
}
