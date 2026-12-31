#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Protocol;
using Pair = System.Collections.Generic.KeyValuePair<DarkwoodMultiplayerFramework.Core.EntityId,UnityEngine.Component>;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static void InstallScheduling()
        {
            Hook(typeof(DarkwoodEntityReplication),"CaptureDeltas",rewrite:nameof(SliceUpdates));
            Hook(typeof(DarkwoodEntityReplication),"CaptureInventoryDeltas",rewrite:nameof(SliceBags));
            Hook(typeof(DarkwoodRuntimeEntityService),"TickHost",before:nameof(CollectChunks),rewrite:nameof(ScanDynamic));
            Hook(typeof(DarkwoodEntityStateAdapter),"Apply",before:nameof(KeepLocalStation));
            InstallLoader();
        }
        // Location.activateOverTime toggles the root of each station, including
        // its Item, Selectable and BoxCollider. That flag describes the host's
        // loaded area, not whether the saw or workbench exists for a guest.
        const byte StationActive=16;
        static float lastStationReport;
        static void KeepLocalStation(Component __0,ref EntityStateWire __1)
        {
            if(!Visiting || !(__0 is Item item) || !item || (__1.Flags&1)!=0)return;
            bool local=item.gameObject.activeSelf;
            if(local==((__1.Flags&StationActive)!=0))return;
            bool saw=item.GetComponent<Saw>()!=null;
            if(!saw && !item.GetComponent<Workbench>())return;
            var s=__1;
            byte flags=(byte)(local?s.Flags|StationActive:s.Flags&~StationActive);
            __1=new EntityStateWire(s.Value,s.Persistent,s.Kind,s.X,s.Y,s.Z,s.Qx,s.Qy,s.Qz,s.Qw,
                s.Health,s.StateA,s.StateB,flags,s.Animation,s.Frame,s.Revision,s.Payloads);
            if(Now>=lastStationReport)
            {
                lastStationReport=Now+5f;
                Log.LogInfo($"[Station] kept guest area state, saw={saw} active={local}");
            }
        }

        // A station's inventory is bound to a permanent object. Temporary
        // unloading also leaves disabled inventories in the scene scan. Never
        // announce those as newly thrown items and immediately collect them.
        static bool SkipRuntimeBag(Component c)
        {
            if(!(c is Inventory inv))return false;
            if(!inv || inv.isWorkbench || Tracked(inv) ||
                Player.Instance && Player.Instance.proxyItem && Player.Instance.proxyItem.gameObject==inv.gameObject)return true;
            if(inv.invType!=Inventory.InvType.itemInv)return false;
            return !inv.gameObject.activeInHierarchy || inv.GetComponentInParent<Workbench>(true) ||
                inv.GetComponentInParent<Saw>(true);
        }
        static IEnumerable<CodeInstruction> SliceUpdates(IEnumerable<CodeInstruction> codes)
            => ReplaceCopy(codes,nameof(SelectUpdates));
        static IEnumerable<CodeInstruction> SliceBags(IEnumerable<CodeInstruction> codes)
            => ReplaceCopy(codes,nameof(SelectBags));
        static IEnumerable<CodeInstruction> ReplaceCopy(IEnumerable<CodeInstruction> codes, string method)
        {
            int count=0;
            foreach (var c in codes)
            {
                if (c.opcode==OpCodes.Call && c.operand is MethodInfo m && m.DeclaringType==typeof(Enumerable)
                        && m.Name=="ToArray" && m.ReturnType==typeof(Pair[]))
                { c.operand=AccessTools.Method(typeof(Fix),method); count++; }
                yield return c;
            }
            if (count!=1) throw new InvalidOperationException("Missing entity list for "+method);
        }
        static int updatePass,bagPass;
        static Pair[] SelectUpdates(IEnumerable<Pair> all) => Select(all,(uint)++updatePass,7,false);
        static Pair[] SelectBags(IEnumerable<Pair> all) => Select(all,(uint)++bagPass,3,true);

        // Batch steady-state play. Keep initial snapshots, catch-up, acknowledgements and removal intact.
        static Pair[] Select(IEnumerable<Pair> all,uint pass,uint mask,bool bags)
        {
            if (!Playing || !Hosting || Game.ReadyPeerCount==0 || Connected.Count!=Game.ReadyPeerCount)
                return all.ToArray();
            var result=new List<Pair>(640);
            foreach(var pair in all)
            {
                var item=pair.Value;
                if (bags && !(item is Inventory)) continue;
                if (!pair.Key.IsPersistent || ((uint)pair.Key.GetHashCode() & mask)==(pass & mask)
                    || !item || item.gameObject.activeInHierarchy)
                    result.Add(pair);
            }
            return result.ToArray();
        }
        static IEnumerable<CodeInstruction> ScanDynamic(IEnumerable<CodeInstruction> codes)
        {
            int count=0;
            foreach(var c in codes)
            {
                if (c.Calls(AccessTools.Method(typeof(DarkwoodEntityScanner),"ScanScene")))
                {
                    c.opcode=OpCodes.Call;
                    c.operand=AccessTools.Method(typeof(Fix),nameof(RuntimeObjects));
                    count++;
                }
                yield return c;
            }
            if(count!=1) throw new InvalidOperationException("Unexpected runtime scan");
        }
        // Only this call needs actors and inventories. Leave other scans in their original order.
        static readonly Queue<GameObject> chunks=new Queue<GameObject>();
        static readonly List<Component> found=new List<Component>(1600);
        static readonly HashSet<int> seen=new HashSet<int>();
        static int scanScene;
        static DarkwoodRuntimeEntityService scanOwner;
        static void CancelScan()
        {
            chunks.Clear(); seen.Clear(); found.Clear(); scanOwner=null; scanScene=0;
        }
        static bool CollectChunks(DarkwoodRuntimeEntityService __instance, float ___nextScan)
        {
            if(!Hosting || Game.ReadyPeerCount==0 || Core.loadingGame)
            {
                if(scanOwner!=null) CancelScan();
                return true;
            }
            var scene=SceneManager.GetActiveScene();
            if(scanOwner!=__instance || scanScene!=scene.handle || chunks.Count==0)
            {
                if(Time.unscaledTime < ___nextScan) return true;
                CancelScan(); scanOwner=__instance; scanScene=scene.handle;
                foreach(var root in scene.GetRootGameObjects())
                {
                    if (!root) continue;
                    if(root.name=="WorldChunks" && root.transform.childCount>0)
                    {
                        found.AddRange(root.GetComponents<Component>());
                        foreach(Transform child in root.transform) if(child) chunks.Enqueue(child.gameObject);
                    }
                    else chunks.Enqueue(root);
                }
            }
            long started=System.Diagnostics.Stopwatch.GetTimestamp();
            while(chunks.Count>0)
            {
                var root=chunks.Dequeue();
                if (root) found.AddRange(root.GetComponentsInChildren<Component>(true).Where(c=>c is Character || c is Inventory));
                if(System.Diagnostics.Stopwatch.GetTimestamp()-started>System.Diagnostics.Stopwatch.Frequency/750) break;
            }
            return chunks.Count==0;
        }
        static IEnumerable<Component> RuntimeObjects(DarkwoodEntityScanner scanner)
        {
            var scene=SceneManager.GetActiveScene();
            if (scanOwner==null || scanScene!=scene.handle || chunks.Count>0)
            {
                foreach(var c in scanner.ScanScene().OrderBy(x => x is Inventory))
                    if(!SkipRuntimeBag(c))yield return c;
                yield break;
            }
            try
            {
                // Announce actors before their inventories, even on prefabs whose
                // Inventory component precedes Character in Unity's component order.
                foreach(var c in found.OrderBy(x => x is Inventory))
                {
                    if (!(c is Character || c is Inventory) || !Belongs(c,scene) || !seen.Add(c.GetInstanceID())) continue;
                    if(SkipRuntimeBag(c))continue;
                    if (DarkwoodEntityScanner.LocalOnly(c)) continue;
                    yield return c;
                }
            }
            finally { CancelScan(); }
        }
        static bool Belongs(Component c, Scene scene)
        {
            if(!c || c.gameObject.scene!=scene || c.GetComponentInParent<Player>()) return false;
            string root=c.transform.root.name;
            return !root.StartsWith("RemotePlayer_",StringComparison.Ordinal) &&
                   !root.StartsWith("DarkwoodMultiplayer",StringComparison.Ordinal);
        }
    }
}
