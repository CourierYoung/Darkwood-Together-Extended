#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // Cache an index for one MoveNext to avoid two dictionary scans per item.
        // Both sides restore parents in SaveManager order and call the original loadComponents.
        static bool? multiplayerLoad;
        static GameObject[] objects;
        static SaveManager.SavedObj[] keys;
        [ThreadStatic] static bool fillingFrame;
        static void UseLoadBudget(System.Collections.IEnumerator __instance, ref bool __result, long __state)
        {
            if(fillingFrame || !__result || !Visiting)return;
            long deadline=__state+System.Diagnostics.Stopwatch.Frequency/200;
            try
            {
                fillingFrame=true;
                for(int i=1;i<6 && __result && System.Diagnostics.Stopwatch.GetTimestamp()<deadline;i++)
                    __result=__instance.MoveNext();
            }
            finally { fillingFrame=false; }
        }
        static void StartSlice(out long __state)=>__state=System.Diagnostics.Stopwatch.GetTimestamp();
        static void InstallLoader()
        {
            // The old co-op loader restored 25 items per frame. Continue in small batches for up to 5 ms.
            // Retain texture cleanup, object order, progress reporting, and exception handling.
            Hook(Adapter("DarkwoodLoadSlicePatch+SlicedLoadEnumerator"),"MoveNext",nameof(StartSlice),nameof(UseLoadBudget));
            Patch(AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(SaveManager),"Load")),
                rewrite:nameof(IndexObjects), final:nameof(EndRead));
        }
        static IEnumerable<CodeInstruction> IndexObjects(IEnumerable<CodeInstruction> codes)
        {
            int count=0;
            foreach(var c in codes)
            {
                if(c.operand is MethodInfo m && m.DeclaringType==typeof(Enumerable) && m.Name=="ElementAt")
                {
                    if(m.ReturnType==typeof(GameObject)) { c.operand=AccessTools.Method(typeof(Fix),nameof(ObjectAt)); count++; }
                    if(m.ReturnType==typeof(SaveManager.SavedObj)) { c.operand=AccessTools.Method(typeof(Fix),nameof(KeyAt)); count++; }
                }
                yield return c;
            }
            if(count!=2) throw new InvalidOperationException("Unexpected loading loop for this game version");
        }
        static GameObject ObjectAt(IEnumerable<GameObject> values,int i)
        {
            if(objects==null && (multiplayerLoad??=Property<bool>(Adapter("CoopSaves"),"Active")))
            {
                objects=values.ToArray();
                Log.LogInfo("[Together] Loading objects in batch "+objects.Length);
            }
            if(objects!=null && values is ICollection<GameObject> c && c.Count==objects.Length) return objects[i];
            return values.ElementAt(i);
        }
        static SaveManager.SavedObj KeyAt(IEnumerable<SaveManager.SavedObj> values,int i)
        {
            if(objects==null) return values.ElementAt(i);
            if(keys==null) keys=values.ToArray();
            if(values is ICollection<SaveManager.SavedObj> c && c.Count==keys.Length) return keys[i];
            return values.ElementAt(i);
        }
        static void EndRead() { objects=null;keys=null;multiplayerLoad=null; }
    }
}
